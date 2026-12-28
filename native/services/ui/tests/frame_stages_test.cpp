// SPDX-License-Identifier: MIT
// Host renderer. Exercise the links installed by the production router (GF fakes bypass wrappers).
#include <cassert>
#include <cstdio>
#include <cstdlib>
#include "../frame_stages.h"
#include "../photo.h"

static unsigned allocations{};
void* operator new(std::size_t bytes) {
    if (void* p = std::malloc(bytes ? bytes : 1)) { ++allocations; return p; }
    throw std::bad_alloc{};
}
void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, std::size_t) noexcept { std::free(p); }

namespace {
using namespace kui::stages;
struct Host final : Backend {
    unsigned links{}, reads{}, calls{}, copies{};
    bool idle() const { return !(links || reads || calls || copies); }
    bool attach(Place) override { ++links; return true; }
    void detach(Place) override { --links; }
    bool gone(KilnOwner) override { return false; }
    bool identify(Frame&) override { ++reads; return false; }
    bool image(Frame&, Stage&) override { ++calls; return false; }
    void visit(Frame&, const Stage&) override { ++copies; }
};
void no_consumer() {
    const auto before = allocations;
    Host host;
    Router router(host);
    KilnRenderStages info{};
    info.size = sizeof info;
    KilnHandle handle{};
    assert(router.read(11, 44, &info) == KILN_ERR_NOT_FOUND);
    assert(router.watch(11, 0, &handle) == KILN_ERR_INVALID_ARGUMENT);
    assert(!handle && host.idle() && allocations == before);
    assert(!kui::photo::active() && !kui::photo::linked());
    assert(allocations == before);
    assert(router.watch(11, KILN_RENDER_BEFORE_WATER, &handle) == KILN_OK && host.links);
    assert(allocations > before);
    router.retire(11);
    const auto after = allocations;
    Frame late{};
    router.begin(late);
    assert(router.read(11, handle, &info) == KILN_ERR_NOT_FOUND);
    assert(host.idle() && allocations == after);
    Consumption one{}, two{};
    assert(one.accepts(0, KILN_RENDER_BEFORE_WATER));
    one.colour = KILN_RENDER_BEFORE_WATER;
    assert(!one.accepts(0, KILN_RENDER_BEFORE_AA) && two.accepts(0, KILN_RENDER_BEFORE_AA));
    assert(!two.accepts(0, KILN_RENDER_AFTER_SCENE));
    std::puts("frame stages: no links, reads, calls or copies without demand");
}
}
#include <string>
#include <array>
#include "../frame_stages.cpp"
#include "../photo.cpp"
namespace kui {
uint64_t now_ms() { return 50; }
void rtex::stop_photo() { photo::workers.clear(); }
}
namespace kui::mesh {
void visit(const stages::Frame&, const stages::Stage&) {}
void retire(KilnOwner) {}
void invalidate(uint32_t) {}
void shutdown() {}
}
// the kept pictures of the world (scene_picture.cpp): what the stages tell them
namespace kui::scene_pictures {
bool waits = false;
int retired = 0, ended = 0;
std::vector<std::pair<uint64_t, kpicture::Camera>> posed;  // (frame, camera)
bool unposed() { return waits; }
void pose(uint64_t view, uint64_t frame, const kpicture::Camera& camera) {
    if (!view) posed.push_back({frame, camera});
}
void retire(KilnOwner) { ++retired; }
void invalidate() { ++ended; }
void shutdown() {}
}  // namespace kui::scene_pictures
#include "work_time_stub.h"
namespace test {
using namespace kui::stages;
namespace r = kiln::gate::functions::render;
struct Block {
    alignas(16) unsigned char data[512]{};
    template<class T> void put(int offset, T value) { std::memcpy(data + offset, &value, sizeof value); }
};
Block app, host, client, primary, preview, secondary, state, inputs, stock;
uint32_t result = 1;
int context{}, target{}, pass{}, post{};
Block eye;
uint64_t number = 7;
uint32_t session = 1;
int active{}, sessions{}, samples{}, messages{}, original_views{}, original_passes{};
bool water = true, reject_glow{}, replace_aa{}, unwind{}, stop{}, cancel{}, nested{}, device = true;
Image input{42, 7}, output{42, 8};
std::string trace;
View invoke{}, borrowed{};
View named{}, nearest{};
using Project = void (*)(void*, const void*);
Project projection{};
KilnGameTapFn captured{};
int entered{}, completed{}, snapshots{}, projections{};
bool level_cut{}, wrong_near{}, leaning{};
bool spoof{}, twice{}, skip_projection{}, bad_matrix{}, tamper{};
void matrix(void* out, const void*) {
    ++projections;
    float* m = static_cast<float*>(out);
    if (level_cut) {
        // A straight down view from Y=50, with the cut and reference at Y=10.
        // W-Z from the biased plane is .5 Z + 20.
        m[0] = m[5] = 1;
        if (leaning) m[2] = -.125f; // .25 m east per metre, reversed depth, half scale
        m[10] = bad_matrix ? .25f : .5f;
        m[11] = 1;
        m[14] = 20;
        eye.put(56 + offsetof(kphoto::View, near_plane), wrong_near ? 39.f : 40.f);
        return;
    }
    m[0] = bad_matrix ? 2 : 1;
    m[5] = 1;
    m[10] = -0.01f;
    m[11] = 1;
    m[14] = 1.01f;
}
float (*threshold)(){};
uint8_t (*equipment)(void*, uint8_t){};
bool reject_equipment{}, retire_inside{};
int bodies{}, weapons{}, photos{};
float stock_body() { ++bodies; return 0.6f; }
uint8_t stock_hide(void* camera, uint8_t mode) {
    assert(camera == &eye && mode == 17);
    ++weapons;
    if (retire_inside) kui::photo::workers.clear();
    return 7;
}
Pass passes[6]{};
Record aa{}, inner{};
KilnHandle a{}, b{};
void end() {
    retire(11);
    retire(22);
}
void original(void* ctx, void* up, void* in) {
    ++original_passes;
    assert(up == state.data + 64 && in == &inputs && ctx == &pass);
    trace += 'A';
    if (unwind) throw 1;
    if (stop) invalidate(KILN_RENDER_STAGES_NO_FRAME);
    if (cancel) end();
}
void middle(void* ctx, void* up, void* in) {
    if (view_kind() == Kind::primary && (current->wanted & KILN_RENDER_BEFORE_AA)) {
        assert((current->seen & KILN_RENDER_BEFORE_AA) && !(current->seen & KILN_RENDER_AFTER_SCENE));
    }
    trace += '[';
    if (replace_aa) trace += 'R';
    else (inner ? inner : original)(ctx, up, in);
    if (current && current->photo && !replace_aa && !stop) {
        assert(current->area_ready && photo_pass.frame == current && photo_pass.scope == ctx && photo_pass.state == up && photo_pass.input == in);
        ++photos;
    }
    trace += ']';
}
template<int N> void* effect(void* ctx, void* o, void* in) {
    assert(ctx == &pass && o && in);
    if (view_kind() == Kind::primary) assert(current->seen & masks[N]);
    trace += char('0' + N);
    return o;
}
void* scene(void* out, void* v, void* c, void* i, void* t) {
    ++original_views;
    assert(out == &result && c == &context && i == &eye && t == &target);
    if (v != &primary) {
        assert(view_kind() != Kind::primary);
        if (!nested) assert(view_kind() == (v == &preview ? Kind::preview : Kind::unknown));
        if (passes[1]) assert(passes[1](&pass, &state, &inputs) == &state);
        return out;
    }
    if (nested) {
        trace += '(';
        for (void* child : {&preview, &secondary})
            assert(invoke(out, child, c, i, t) == out);
        trace += ')';
        assert(view_kind() == Kind::primary && !current->seen);
    }
    for (int n = 1; n <= 5; ++n) {
        if (!passes[n] || (!water && n == 1)) continue;
        void* obj = n == 5 ? static_cast<void*>(&post) : &state;
        assert(passes[n](&pass, obj, &input) == obj);
        if (n == 1 && view_kind() == Kind::primary) assert(current->water_returned);
        if (!water || view_kind() != Kind::primary) assert(!current || !current->water_returned);
    }
    if (projection && !skip_projection) {
        alignas(16) float m[16]{};
        Block desc;
        desc.put(4, 1.f); desc.put(8, 1.f); desc.put(12, 101.f); desc.put(16, 1.57079633f);
        desc.put(72, uint8_t{1});
        projection(m, &desc);
        if (twice) projection(m, &desc);
    }
    if (aa) aa(&pass, state.data + 64, &inputs);
    if (level_cut) eye.put(56 + offsetof(kphoto::View, near_plane), 1.f);
    if (tamper) eye.data[56] ^= 1;
    state.put(256, float(number)); state.put(320, float(number) + 0.5f);  // the scene draw's last act: this frame's matrices
    return out;
}
void frame() {
    trace.clear();
    ++number;
    assert(invoke(&result, &primary, &context, &eye, &target) == &result);
    assert(!current && !Recording::active);
}
// The stage link is outside the photo link, regardless of installation order.
void* subscriber(void* out, void* v, void* c, void* i, void* t) {
    return (nearest && !spoof ? nearest : scene)(out, v, c, i, t);
}
void* inside_view(void* out, void* v, void* c, void* i, void* t) {
    return (borrowed ? borrowed : scene)(out, v, c, i, t);
}
KilnResult entry(KilnOwner owner, uint32_t id, const KilnHookOrder* order, void* fn, void** next_fn, KilnHandle* h) {
    assert(owner == 77 && order && order->size == sizeof *order);
    *next_fn = nullptr;
    if (id == r::hideThreshold::kStableId) {
        threshold = reinterpret_cast<decltype(threshold)>(fn); *next_fn = reinterpret_cast<void*>(&stock_body); *h = 20;
    } else if (id == kiln::gate::functions::players::equipmentVisibility::kStableId) {
        if (reject_equipment) return KILN_ERR_UNAVAILABLE;
        equipment = reinterpret_cast<decltype(equipment)>(fn); *next_fn = reinterpret_cast<void*>(&stock_hide); *h = 21;
    } else if (id == r::view::kStableId && order->priority == 50) {
        borrowed = reinterpret_cast<View>(fn); *next_fn = reinterpret_cast<void*>(&subscriber); *h = 22;
    } else if (id == r::view::kStableId && order->priority == INT32_MIN + 1) {
        nearest = reinterpret_cast<View>(fn); *next_fn = reinterpret_cast<void*>(&scene); *h = 23;
    } else if (id == r::view::kStableId) {
        assert(order->priority == 100);
        invoke = reinterpret_cast<View>(fn); *next_fn = reinterpret_cast<void*>(&inside_view); *h = 10;
    } else if (id == r::passRecord::kStableId) {
        if (order->priority > 0) {
            aa = reinterpret_cast<Record>(fn); *next_fn = reinterpret_cast<void*>(&middle); *h = 11;
        } else {
            assert(order->priority < 0);
            inner = reinterpret_cast<Record>(fn); *next_fn = reinterpret_cast<void*>(&original); *h = 12;
        }
    } else if (id == r::preWater::kStableId) {
        passes[1] = reinterpret_cast<Pass>(fn); *next_fn = reinterpret_cast<void*>(&effect<1>); *h = 1;
    } else {
        assert(id == r::glowPre::kStableId);
        if (reject_glow) return KILN_ERR_UNAVAILABLE;
        passes[5] = reinterpret_cast<Pass>(fn); *next_fn = reinterpret_cast<void*>(&effect<5>); *h = 5;
    }
    ++active;
    return KILN_OK;
}
KilnResult call(KilnOwner owner, KilnStr name, const KilnHookOrder*, void* fn, void** next_fn, KilnHandle* h) {
    const std::string s(name.ptr, name.len);
    assert(owner == 77);
    if (s == "render.primaryFrame#primaryView") {
        named = reinterpret_cast<View>(fn); *next_fn = reinterpret_cast<void*>(invoke); *h = 24;
        ++active; return KILN_OK;
    }
    if (s == "render.sceneDraw#sceneProjection") {
        projection = reinterpret_cast<Project>(fn); *next_fn = reinterpret_cast<void*>(&matrix); *h = 25;
        ++active; return KILN_OK;
    }
    int n = s == "render.sceneDraw#firstEffectPass" ? 2 : s == "render.sceneDraw#secondEffectPass" ? 3 : 4;
    assert(n != 4 || s == "render.sceneDraw#thirdEffectPass");
    passes[n] = reinterpret_cast<Pass>(fn);
    *next_fn = reinterpret_cast<void*>(n == 2 ? &effect<2> : n == 3 ? &effect<3> : &effect<4>);
    *h = n;
    ++active;
    return KILN_OK;
}
KilnResult remove(KilnHandle h) {
    if (h == 20) threshold = nullptr;
    else if (h == 21) equipment = nullptr;
    else if (h == 22) borrowed = nullptr;
    else if (h == 23) nearest = nullptr;
    else if (h == 24) named = nullptr;
    else if (h == 25) projection = nullptr;
    else if (h == 26) captured = nullptr;
    else if (h == 10) invoke = nullptr;
    else if (h == 11) aa = nullptr;
    else if (h == 12) inner = nullptr;
    else { assert(h <= 5 && passes[h]); passes[h] = nullptr; }
    assert(--active >= 0);
    return KILN_OK;
}
KilnRenderStages status(KilnOwner owner, KilnHandle h) {
    KilnRenderStages out{};
    out.size = sizeof out;
    assert(read(owner, h, &out) == KILN_OK);
    return out;
}
void absence(KilnApi& api) {
    using kui::photo::no_equipment;
    static KilnClientApi source{};
    static KilnTypesApi types{};
    static KilnWorldApi world{};
    static uint32_t player = 9, parent = 10, count = 1;
    static bool changed{}, unreadable{};
    source.header.size = sizeof source;
    source.state = [](KilnClientState* s) -> KilnResult {
        s->local_player = player;
        s->client_session = session;
        return KILN_OK;
    };
    types.header.size = sizeof types;
    types.type_by_name = [](KilnStr n) -> const KilnType* {
        assert(std::string_view(n.ptr, n.len) == "keen::ecs::DespawnLink");
        return reinterpret_cast<const KilnType*>(&types);
    };
    types.type_info = [](const KilnType*, KilnTypeInfo* t) -> KilnResult {
        t->kind = KILN_TYPE_STRUCT; t->type_size = 4; t->field_count = 1;
        return KILN_OK;
    };
    types.type_field = [](const KilnType* t, uint32_t, KilnTypeField* f) -> KilnResult {
        *f = {KilnStr{"parentEntityId", 14}, t, 4};
        return KILN_OK;
    };
    types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    world.header.size = sizeof world;
    world.component_hash = [](KilnStr n) -> uint32_t {
        const std::string_view name(n.ptr, n.len);
        return name == "VisualEquipment" ? 1 : name == "DespawnLink" ? 2 : 0;
    };
    world.ecs_query = [](KilnOwner owner, const KilnEcsQueryRequest* q, KilnObjectRef* rows,
                         uint32_t capacity, uint32_t* required, uint32_t*) -> KilnResult {
        assert(owner == 77 && q->world_kind == KILN_WORLD_CLIENT && q->component_count == 2 &&
               q->components[0] == 1 && q->components[1] == 2);
        *required = count;
        if (capacity < count) return KILN_ERR_BUFFER_TOO_SMALL;
        for (unsigned i = 0; i < count; ++i) rows[i].entity = i + 1;
        if (changed) player = parent;
        return KILN_OK;
    };
    world.ecs_snapshot = [](KilnOwner owner, const KilnObjectRef* row, uint32_t component, void* out,
                            uint32_t capacity, uint32_t* size) -> KilnResult {
        assert(owner == 77 && component == 2 && capacity >= 8);
        if (unreadable) return KILN_ERR_UNAVAILABLE;
        *size = 8;
        const uint32_t id = row->entity == count ? parent : 100;
        std::memcpy(static_cast<char*>(out) + 4, &id, 4);
        return KILN_OK;
    };
    api.service = [](KilnStr n, uint32_t) -> const void* {
        const std::string_view name(n.ptr, n.len);
        if (name == KILN_CLIENT_SERVICE) return &source;
        if (name == KILN_TYPES_SERVICE) return &types;
        if (name == KILN_WORLD_SERVICE) return &world;
        return nullptr;
    };
    assert(!no_equipment(session + 1) && no_equipment(session)); // another player's weapon
    count = 33; parent = player;
    assert(!no_equipment(session)); // local attachment on the second walk
    parent = 10; unreadable = true;
    assert(!no_equipment(session));
    unreadable = false; changed = true;
    assert(!no_equipment(session)); // the character changed while checking its equipment
    changed = false; count = 0;
    assert(no_equipment(session));
    api.service = nullptr;
    std::puts("photo: remote, local, unreadable, respawn and empty equipment checks passed");
}
void run() {
    KilnApi api{};
    KilnGateFunctionsApi gf{};
    gf.header.size = sizeof gf;
    gf.wrap = entry;
    gf.wrap_call = call;
    gf.unsubscribe = remove;
    kiln::gate::functions::bind(&gf);
    kui::g_api = &api;
    absence(api);
    api.feature = [](KilnStr) { return true; };
    api.constant = [](KilnStr key, int64_t* out) -> KilnResult {
        const std::string s(key.ptr, key.len);
        *out = s == "ui/client.area_ready" ? 40 : s == "preview/client.preview" ? 32 : s == "stages/view.post" ? 32 : s == "stages/view.colour" ? 16 :
               s == "stages/view.aa" ? 64 : s == "stages/view.output" ? 128 :
               s == "upscale/client.in.color" ? 16 : s == "camera/render.client_world" ? 24 :
               s == "mesh/state.view" ? 256 : s == "mesh/state.projection" ? 320 : 8;
        return KILN_OK;
    };
    api.session = [](KilnSessionInfo* s) -> KilnResult {
        ++sessions;
        s->sessions[KILN_WORLD_CLIENT] = session;
        s->worlds[KILN_WORLD_CLIENT] = 99;
        return KILN_OK;
    };
    app.put(8, &host); host.put(8, &client); client.put(8, &primary); client.put(24, uintptr_t{99});
    client.put(40, uint8_t{1});
    client.put(32, &stock); stock.put(8, &preview);
    primary.put(8, &state); state.put(16, input); state.put(32, &post); state.put(128, output);
    inputs.put(16, input);
    ready(false);
    assert(watch(11, all, &a) == KILN_ERR_UNAVAILABLE);
    ready(true);
    assert(read(11, 1, nullptr) == KILN_ERR_NOT_FOUND);
    assert(!active && !sessions && !samples);
    reject_equipment = true;
    assert(!kui::photo::connect() && !active && !kui::photo::active());
    reject_equipment = false;
    assert(kui::photo::connect() && active == 6);
    assert(threshold() == 0.6f && equipment(&eye, 17) == 7);
    kui::photo::workers.publish(1, 1);
    assert(threshold() == 1e30f && equipment(&eye, 17) == 1);
    frame();
    assert(photos == 1 && !photo_pass.frame && original_views == 1 && original_passes == 1);
    // Another visit to the same recording cannot spend the photo twice.
    assert(invoke(&result, &primary, &context, &eye, &target) == &result);
    assert(photos == 1 && original_views == 2 && !photo_pass.frame);
    auto late_photo = borrowed;
    auto late_threshold = threshold;
    auto late_equipment = equipment;
    retire_inside = true;
    assert(equipment(&eye, 17) == 7 && threshold() == 0.6f && bodies == 3 && weapons == 3);
    kui::photo::disconnect();
    const auto after = allocations;
    const auto reads = sessions + samples;
    assert(late_photo(&result, &primary, &context, &eye, &target) == &result);
    assert(photos == 1 && !photo_pass.frame && sessions + samples == reads);
    assert(!active && !kui::photo::linked() && !kui::photo::active() && allocations == after);
    std::puts("photo: partial attach, both originals, primary recorder, self-retire and idle passed");
    assert(!entered && !completed && !snapshots && !named && !nearest && !projection && !captured);
    static const kui::photo::Hooks hooks{
        [](kui::photo::Visit& visit) {
            assert(visit.frame.client == uintptr_t(&client) && visit.frame.photo == 2);
            ++entered;
            visit.draw.selection = 62;
            if (level_cut) visit.draw.cut = {true, 10, 10};
            if (leaning) visit.draw.cut.rise_x = .25f;
            return true;
        },
        [](const kui::photo::Visit& visit) {
            if (visit.complete()) ++completed;
        },
        [](uint64_t id, uintptr_t renderer) {
            assert(id == 2 && renderer == uintptr_t(&client));
            ++snapshots;
        }};
    assert(!kui::photo::connect_camera(hooks, false) && !active);
    gf.subscribe_tap = [](KilnOwner owner, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* user, KilnHandle* h) -> KilnResult {
        assert(owner == 77 && !user && d->priority < -100 && d->mode == KILN_GF_TAP_OBSERVE);
        *h = 26; captured = fn; ++active; return KILN_OK;
    };
    auto feature = api.feature;
    api.feature = [](KilnStr name) { return std::string_view(name.ptr, name.len) != "qualified/render.primary_frame"; };
    assert(!kui::photo::connect_camera(hooks, true) && !active && !threshold && !equipment);
    assert(kui::photo::connect() && !named && !nearest && !projection && !captured);
    kui::photo::disconnect();
    api.feature = feature;
    assert(kui::photo::connect_camera(hooks, false) && named && nearest && projection && captured);
    assert(!threshold && !equipment);
    kui::photo::workers.publish(2, 1);
    retire_inside = false;
    assert(late_threshold() == 0.6f && late_equipment(&eye, 17) == 7);
    assert(!kui::photo::workers.sample().seen && !kui::photo::workers.sample().armed);
    kphoto::View v{};
    v.near_plane = 1; v.far_plane = 101; v.fov = 1.57079633f;
    eye.put(56, v);
    eye.data[255] = 127;
    const Block saved = eye;
    auto attempt = [&] {
        ++number;
        const auto before = original_views;
        assert(named(&result, &primary, &context, &eye, &target) == &result);
        assert(!current && !photo_pass.frame && before + 1 == original_views);
        assert(eye.data[255] == 127);
    };
    frame(); // no named caller
    assert(!entered && projections == 1);
    attempt();
    assert(entered == 1 && projections == 2 && completed == 1 && !std::memcmp(&eye, &saved, sizeof eye));
    KilnRegisters regs{};
    regs.rsi = uintptr_t(&client);
    captured(&regs, 0, nullptr);
    assert(snapshots == 1);
    level_cut = true;
    v.position[1] = int64_t(50) << 32;
    v.rotation[0] = v.rotation[3] = std::sqrt(.5f);
    eye.put(56, v);
    attempt();
    assert(completed == 2);
    bad_matrix = true; attempt(); bad_matrix = false;
    wrong_near = true; attempt(); wrong_near = false;
    assert(completed == 2);
    leaning = true;
    attempt();
    assert(completed == 3);
    bad_matrix = true; attempt(); bad_matrix = false;
    wrong_near = true; attempt(); wrong_near = false;
    assert(completed == 3);
    leaning = false;
    level_cut = false;
    eye = saved;
    std::puts("camera photo: horizontal and sloping cuts, lighting near, foreign matrix and wrong near passed");
    for (auto* fault : {&spoof, &twice, &skip_projection, &bad_matrix, &tamper, &replace_aa, &stop}) {
        *fault = true; attempt(); *fault = false;
        eye = saved;
        assert(completed == 3);
    }
    result = 0; attempt(); result = 1;
    assert(completed == 3);
    kui::photo::workers.clear();
    kui::photo::disconnect();
    assert(!active && !named && !nearest && !projection && !captured);
    std::puts("camera photo: named primary, projection, AA, original result, observer and zero hide links passed");
    const uint32_t early_bits = early & ~KILN_RENDER_BEFORE_AA;
    for (int order : {0, 1}) {
        auto first = [&] { assert(watch(11, early_bits, &a) == KILN_OK); };
        auto second = [&] { assert(watch(22, all ^ early_bits, &b) == KILN_OK); };
        if (order) { second(); first(); } else { first(); second(); }
        assert(active == 8 && status(22, b).reason == KILN_RENDER_STAGES_NO_FRAME);
        assert(read(22, a, nullptr) == KILN_ERR_NOT_FOUND);
        KilnRenderStages short_record{};
        assert(read(11, a, &short_record) == KILN_ERR_INVALID_ARGUMENT);
        nested = true;
        int views = original_views, originals = original_passes;
        frame();
        assert(original_views == views + 3 && original_passes == originals + 1);
        assert(trace == "(11)12345[A]" && status(11, a).available == early_bits);
        assert(status(22, b).frame == number && status(22, b).available == (all ^ early_bits));
        {
            nested = false;
            const auto last = number;
            for (auto kind : {Kind::photo, Kind::secondary, Kind::preview}) {
                Borrow borrow(kind);
                ++number;
                assert(invoke(&result, &primary, &context, &eye, &target) == &result);
                assert(view_kind() == kind && !current->seen && status(22, b).frame == last);
            }
        }
        for (void* child : {&preview, &secondary}) {
            assert(invoke(&result, child, &context, &eye, &target) == &result);
            assert(!current && status(22, b).frame < number);
        }
        water = false; replace_aa = true;
        frame();
        assert(trace == "2345[R]" && status(11, a).reason == KILN_RENDER_STAGES_MISSING);
        assert(status(22, b).available == KILN_RENDER_BEFORE_AA);
        water = true; replace_aa = false;
        Predicate p{};
        p.mode = 2; p.backend[1] = 9; p.enabled[1] = 1;
        state.put(64, p); state.put(128, input);
        frame();
        assert(status(22, b).reason == KILN_RENDER_STAGES_LAYOUT && status(22, b).available == KILN_RENDER_BEFORE_AA);
        state.put(128, output);
        frame();
        assert(status(22, b).reason == KILN_RENDER_STAGES_READY);
        // A kept picture gets the camera of the frame that drew it, read after the scene draw wrote it, and only the
        // player's own view gives one to the player's picture.
        namespace pictures = kui::scene_pictures;
        assert(pictures::posed.empty());
        pictures::waits = true;
        nested = true; frame(); nested = false;
        pictures::waits = false;
        assert(pictures::posed.size() == 1 && pictures::posed[0].first == number);
        assert(pictures::posed[0].second.view[0] == float(number) && pictures::posed[0].second.projection[0] == float(number) + 0.5f);
        frame();
        assert(pictures::posed.size() == 1);
        pictures::posed.clear();
        unwind = true;
        try { frame(); assert(false); } catch (int) {}
        assert(!current && !Recording::active);
        unwind = false;
        const int ends = pictures::ended;
        stop = true; frame(); stop = false;
        assert(pictures::ended == ends + 1);
        assert(!status(11, a).frame && !status(22, b).available);
        ++session;
        frame();
        assert(status(22, b).session == session);
        device = false; frame(); device = true;
        assert(status(22, b).reason == KILN_RENDER_STAGES_DEVICE);
        primary.put(8, uintptr_t{}); frame(); primary.put(8, &state);
        assert(status(11, a).reason == KILN_RENDER_STAGES_LAYOUT);
        auto late = invoke;
        const int gone = pictures::retired;
        cancel = true; frame(); cancel = false;
        assert(pictures::retired == gone + 2);
        int reads = sessions + samples;
        assert(!active && !aa && !invoke && !inner);
        assert(late(&result, &primary, &context, &eye, &target) == &result);
        assert(read(11, a, nullptr) == KILN_ERR_NOT_FOUND && sessions + samples == reads);
    }
    reject_glow = true;
    assert(watch(11, all, &a) == KILN_OK && status(11, a).reason == KILN_RENDER_STAGES_UNSUPPORTED);
    frame();
    assert(status(11, a).available == (all ^ KILN_RENDER_BEFORE_GLOW));
    kui::vkwork::gate.stop();
    invalidate(KILN_RENDER_STAGES_DEVICE);
    const int prior = samples;
    frame();
    assert(status(11, a).frame == 0 && samples == prior);
    shutdown();
    assert(!active && read(11, a, nullptr) == KILN_ERR_NOT_FOUND);
    kiln::gate::functions::bind(nullptr);
    std::printf("frame stages: both orders, %d original views, %d game recorders, %d warnings, idle and stop passed\n",
                original_views, original_passes, messages);
}
}
namespace kui {
const KilnApi* g_api{};
KilnOwner g_owner = 77;
void logf(int, const char*, ...) { ++test::messages; }
bool gpu_frames::recording(uintptr_t& app, uintptr_t& graph, uintptr_t& device, KilnRenderGpuFrames& clocks) {
    ++test::samples;
    app = uintptr_t(&test::app);
    graph = 42; device = 43; clocks.next = test::number; clocks.completed = clocks.next - 2;
    return test::device;
}
}
int main() { no_consumer(); test::run(); }
