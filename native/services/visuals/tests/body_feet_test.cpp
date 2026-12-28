// SPDX-License-Identifier: MIT
// The soles of a body with a shape against the ground (body_scale.cpp, body_feet_core.h): the service as it ships in a
// made-up client. The two functions that bring the ground into the character's space, and the switch that takes the foot
// solver out on level ground, are written after the game's (docs/re/character-editor-body.md 3.10).
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "body_scale.h"
#include "body_scale_core.h"
#include "bone_layer.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"

namespace kbl {
bool layer_draws_sizes() { return true; }
}  // namespace kbl

namespace {
int g_fail = 0;
void check(bool ok, const std::string& what) {
    if (ok) return;
    std::fprintf(stderr, "FAIL: %s\n", what.c_str());
    ++g_fail;
}
KilnStr str(const char* s) { return {s, std::strlen(s)}; }
std::string text(KilnStr s) { return {s.ptr, s.len}; }
std::string num(double v) {
    char b[32];
    std::snprintf(b, sizeof b, "%.4g", v);
    return b;
}
template <class T>
T get(const uint8_t* p) {
    T v;
    std::memcpy(&v, p, sizeof v);
    return v;
}
template <class T>
void put(uint8_t* p, const T& v) { std::memcpy(p, &v, sizeof v); }

// ---- the game ----
constexpr double kPi = 3.14159265358979;
const float kFlat = static_cast<float>(std::cos(10 * kPi / 180));     // the player's flatGroundMaxAngle
const float kValid = static_cast<float>(std::cos(45 * kPi / 180));    // the player's angleValidityThreshold
// What the solver adds to a standing pose on level ground once it is in, in the character's own space (metres): measured
// with the game's functions on a male player with the old proportions.
constexpr float kLift = 0.0141f;
constexpr uint32_t kScaleAt = 0x400, kKindAt = 0xfc4, kEntityAt = 0xfb0;
constexpr uint32_t kGround = 0x68, kLeft = 0x90, kRight = 0xb8, kPaws = 0x98, kPawStride = 0x1c, kPawNormal = 0xc, kPawCount = 0xc;
constexpr uint8_t kClient = 1, kServer = 3;

struct Vec { float x, y, z; };
struct Plane { Vec n; float d; };
struct Planes { Plane at[4]; uint8_t valid[4]; };  // the collider's, then each foot's

Plane into(const uint8_t* instance, Vec n, Vec p) {
    const float s = get<float>(instance + kScaleAt);
    const Vec m{n.x / s, n.y / s, n.z / s}, q{p.x / s, p.y / s, p.z / s};  // the inverse of the drawn matrix, scale and all
    return {m, -(m.x * q.x + m.y * q.y + m.z * q.z)};
}
void bring(const uint8_t* instance, Planes* out, int i, const uint8_t* normal, Vec p) {
    out->at[i] = into(instance, get<Vec>(normal), p);
    out->valid[i] = out->at[i].n.y > kValid;
}
void KILN_CALL feet_planes(void* const* eval, void* node, const void*, uint8_t* ground, const void* run) {
    check(run == &g_fail, "the last argument is handed on");
    const auto* it = static_cast<const uint8_t*>(eval[0]);
    auto* out = static_cast<Planes*>(node);
    bring(it, out, 0, ground + kGround, {0, 0, 0});
    bring(it, out, 1, ground + kLeft, get<Vec>(ground + kLeft - 12));
    bring(it, out, 2, ground + kRight, get<Vec>(ground + kRight - 12));
}
void KILN_CALL paw_planes(void* const* eval, void* node, const void* settings, uint8_t* ground, const void*) {
    const auto* it = static_cast<const uint8_t*>(eval[0]);
    auto* out = static_cast<Planes*>(node);
    bring(it, out, 0, ground + kGround, {0, 0, 0});
    const auto* paws = get<const uint8_t*>(ground + kPaws);
    for (uint32_t i = 0; i < get<uint32_t>(static_cast<const uint8_t*>(settings) + kPawCount) && i < 3; ++i)
        bring(it, out, static_cast<int>(i) + 1, paws + i * kPawStride + kPawNormal, get<Vec>(paws + i * kPawStride));
}
float solver_weight(const Planes& p) {
    if (!p.valid[0] || p.at[0].n.y < kFlat) return 1;
    return std::fmin(1.f, std::fmax(0.f, (p.at[0].n.y - 1) / (kFlat - 1)));
}

using PlanesFn = void(KILN_CALL*)(void* const*, void*, const void*, uint8_t*, const void*);
struct Link { uintptr_t target; PlanesFn fn; KilnHandle handle; };
std::vector<Link> g_links;
KilnHandle g_next = 1;
bool g_refuse = false, g_feature = true;
PlanesFn entry(PlanesFn target) {
    for (const Link& l : g_links)
        if (l.target == reinterpret_cast<uintptr_t>(target)) return l.fn;
    return target;
}

// A body: its RenderTransform as the service leaves it, its graph's instance, and the ground its feet found.
struct Body {
    uint32_t id;
    float own = 1;
    uint8_t kind = kClient;
    std::vector<uint8_t> current = std::vector<uint8_t>(56), render = std::vector<uint8_t>(56), instance = std::vector<uint8_t>(0xfd0),
                         ground = std::vector<uint8_t>(0xd0), paws = std::vector<uint8_t>(3 * kPawStride);
};
std::vector<Body*> g_drawn;  // what the program draws in this step
Vec tilted(double degrees) { return {0, static_cast<float>(std::cos(degrees * kPi / 180)), static_cast<float>(std::sin(degrees * kPi / 180))}; }

struct Wrap { int32_t program; KilnWrapStageFn fn; void* user; KilnHandle handle; };
std::vector<Wrap> g_wraps;
KilnTickFn g_pre = nullptr;
uint64_t g_step = 0;

void step() {
    KilnTickInfo tick{};
    tick.step = ++g_step;
    g_pre(&tick, nullptr);
    for (Body* b : g_drawn) {
        for (int i = 0; i < 3; ++i) put(b->current.data() + 40 + 4 * i, b->own);
        b->render = b->current;
    }
    KilnGameSlice slice{};
    slice.size = sizeof slice;
    slice.world_kind = KILN_WORLD_CLIENT;
    slice.count = static_cast<uint32_t>(g_drawn.size());
    for (const Wrap& w : std::vector<Wrap>(g_wraps))
        if (w.program == 0) w.fn(&slice, w.user);
    for (Body* b : g_drawn) {
        put(b->instance.data() + kScaleAt, get<float>((b->kind == kClient ? b->render : b->current).data() + 40));
        put(b->instance.data() + kEntityAt, b->id);
        put(b->instance.data() + kKindAt, b->kind);
    }
}

// The body on a plane through the place it stands at, tilted so, with one foot `up` (times its size) higher.
Planes stand(Body& b, bool biped, double tilt = 0, float up = 0) {
    const float s = get<float>(b.instance.data() + kScaleAt);
    const Vec n = tilted(tilt);
    put(b.ground.data() + kGround, n);
    uint8_t* const feet = biped ? b.ground.data() + kLeft - 12 : b.paws.data();
    const uint32_t stride = biped ? kRight - kLeft : kPawStride;
    for (uint32_t i = 0; i < (biped ? 2u : 3u); ++i) {
        const float z = (i ? .15f : -.1f) * s, y = -z * n.z / n.y + (i ? 0 : up * s);
        put(feet + i * stride, Vec{.1f * s, y, z});
        put(feet + i * stride + 12, n);
    }
    if (!biped) put(b.ground.data() + kPaws, b.paws.data());
    const auto ground = b.ground, paws = b.paws;
    uint8_t settings[16] = {};
    put(settings + kPawCount, uint32_t{3});
    void* const eval[1] = {b.instance.data()};
    Planes out{};
    entry(biped ? &feet_planes : &paw_planes)(eval, &out, settings, b.ground.data(), &g_fail);
    check(ground == b.ground && paws == b.paws, "what the rays found stays as it was");
    return out;
}
// How far the drawn soles are above level ground, in metres.
float gap(Body& b) { return get<float>(b.instance.data() + kScaleAt) * solver_weight(stand(b, true)) * kLift; }

bool same_bits(const Planes& a, const Planes& b) { return std::memcmp(&a, &b, sizeof a) == 0; }
bool same(const Planes& a, const Planes& b) {
    for (int i = 0; i < 4; ++i) {
        const Plane &p = a.at[i], &q = b.at[i];
        if (a.valid[i] != b.valid[i] || std::fabs(p.n.x - q.n.x) > 1e-5f || std::fabs(p.n.y - q.n.y) > 1e-5f ||
            std::fabs(p.n.z - q.n.z) > 1e-5f || std::fabs(p.d - q.d) > 1e-5f)
            return false;
    }
    return true;
}

// ---- Kiln's core ----
KilnApi g_api{};
KilnWorldApi g_world{};
KilnCapsApi g_caps{};
KilnHooksApi g_hooks{};
KilnTypesApi g_types{};
std::vector<std::string> g_log;
std::map<std::string, uint32_t> g_rows;

struct Type { const char* name; uint32_t size; std::vector<std::pair<const char*, std::pair<uint64_t, uint32_t>>> fields; };
const std::vector<Type>& types() {
    static const std::vector<Type> all = {{"keen::ecs::CurrentTransform", 56, {{"transform", {0, 56}}}},
                                          {"keen::ecs::RenderTransform", 56, {{"transform", {0, 56}}}},
                                          {"keen::WorldTransform", 56, {{"scale", {40, 12}}}}};
    return all;
}

void fake_core() {
    g_world.header = {sizeof g_world, KILN_WORLD_VERSION};
    g_world.game_world_session = [](uint32_t) { return uint64_t{5}; };
    g_world.game_program_find = [](uint32_t, KilnStr name) -> int32_t { return text(name) == "render_transform_with_teleport" ? 0 : -1; };
    g_world.game_program_list = [](uint32_t, int32_t, int32_t list, KilnStr* names, uint32_t) -> int32_t {
        return names[0] = str(list == KILN_GAME_LIST_READ ? "CurrentTransform" : "RenderTransform"), 1;
    };
    g_world.game_program_wrap = [](KilnOwner, uint32_t, int32_t program, int32_t, int32_t, KilnWrapStageFn fn, void* user,
                                   KilnHandle* out) -> KilnResult {
        g_wraps.push_back({program, fn, user, g_next});
        return *out = g_next++, KILN_OK;
    };
    g_world.game_program_unwrap = [](KilnHandle h) -> KilnResult {
        return std::erase_if(g_wraps, [&](const Wrap& w) { return w.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_world.game_wrap_info = [](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        return out->state = KILN_WRAP_ACTIVE, out->disabled = KILN_WRAP_OK, KILN_OK;
    };
    g_world.game_slice_iterate = [](KilnGameSlice* s, KilnSliceEntityFn each, void* user) -> KilnResult {
        for (uint32_t row = 0; row < s->count; ++row) {
            uint64_t iter = row;
            if (g_drawn[row]->kind == kClient && each(&iter, row, g_drawn[row]->id, user)) break;
        }
        return KILN_OK;
    };
    g_world.game_slice_slot = [](KilnGameSlice*, const uint64_t* iter, int32_t list, int32_t, uint32_t* size, uint8_t* writable) -> void* {
        *size = 56, *writable = list == KILN_GAME_LIST_WRITE;
        return (list == KILN_GAME_LIST_WRITE ? g_drawn[*iter]->render : g_drawn[*iter]->current).data();
    };
    g_world.register_program_world = [](KilnOwner, uint32_t, const KilnProgramDesc*, KilnHandle*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };

    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr) -> KilnResult { return g_rows[text(name)] = state, KILN_OK; };
    g_caps.find = [](KilnStr, KilnCapRow*) -> KilnResult { return KILN_ERR_NOT_FOUND; };

    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.raw_detour = [](KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) -> KilnResult {
        if (g_refuse) return KILN_ERR_UNAVAILABLE;
        *original = reinterpret_cast<void*>(target);
        g_links.push_back({target, reinterpret_cast<PlanesFn>(fn), g_next});
        return *out = g_next++, KILN_OK;
    };
    g_hooks.revoke = [](KilnHandle h) -> KilnResult {
        return std::erase_if(g_links, [&](const Link& l) { return l.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };

    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        for (const Type& t : types())
            if (text(name) == t.name) return reinterpret_cast<const KilnType*>(&t);
        return nullptr;
    };
    g_types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        const Type& t = *reinterpret_cast<const Type*>(type);
        out->kind = KILN_TYPE_STRUCT, out->type_size = t.size, out->field_count = static_cast<uint32_t>(t.fields.size());
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType* type, uint32_t i, KilnTypeField* out) -> KilnResult {
        static std::map<uint32_t, Type> sized;  // a field's type: only its size is asked for
        const auto& f = reinterpret_cast<const Type*>(type)->fields.at(i);
        const Type& t = sized.try_emplace(f.second.second, Type{"", f.second.second, {}}).first->second;
        *out = {str(f.first), reinterpret_cast<const KilnType*>(&t), f.second.first};
        return KILN_OK;
    };

    g_types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };

    g_api.size = sizeof g_api;
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.side = [] { return uint32_t{KILN_SIDE_CLIENT}; };
    g_api.log = [](KilnOwner, int32_t level, KilnStr line) { g_log.push_back((level == KILN_LOG_WARN ? "WARN " : "") + text(line)); };
    g_api.feature = [](KilnStr) { return g_feature; };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        static const std::map<std::string, int64_t> all = {
            {"anim/instance.kind", kKindAt}, {"anim/instance.entity", kEntityAt}, {"anim/instance.client_kind", kClient},
            {"anim/feet.ground", kGround}, {"anim/feet.left", kLeft}, {"anim/feet.right", kRight}, {"anim/paws.ground", kGround},
            {"anim/paws.list", kPaws}, {"anim/paws.stride", kPawStride}, {"anim/paws.normal", kPawNormal}, {"anim/paws.count", kPawCount}};
        const auto c = all.find(text(name));
        return c == all.end() ? KILN_ERR_NOT_FOUND : (*out = c->second, KILN_OK);
    };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string n = text(name);
        *out = n == "anim/FeetPlanes" ? reinterpret_cast<uintptr_t>(&feet_planes) : n == "anim/PawPlanes" ? reinterpret_cast<uintptr_t>(&paw_planes) : 0;
        return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n = text(name);
        return n == KILN_HOOKS_SERVICE ? static_cast<const void*>(&g_hooks) : n == KILN_TYPES_SERVICE ? &g_types : nullptr;
    };
    g_api.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn fn, void*, KilnHandle* out) -> KilnResult {
        return g_pre = fn, *out = g_next++, KILN_OK;
    };
    g_api.unsubscribe = [](KilnHandle) -> KilnResult { return KILN_OK; };
}

constexpr KilnOwner kMod = 7;
void shape(uint32_t entity, float height) {
    const KilnVisualsBodyShape row{entity, height, height, 1};
    check(kbs::body_shapes(kMod, &row, 1, sizeof row, 0) == KILN_OK, "a shape is taken");
}
bool logged(std::string_view part) {
    int n = 0;
    for (const std::string& l : g_log) n += l.find(part) != std::string::npos;
    return n == 1;
}
constexpr float kSizes[] = {.5f, .8f, .95f, 1.05f, 1.06f, 1.25f, 1.48f, 2.f};

// ---- the tests ----
void soles() {
    Body b{5};
    g_drawn = {&b};
    step();
    check(gap(b) == 0, "at the game's own size the soles are on the ground");
    for (float s : kSizes) {
        shape(5, s);
        step(), step();
        check(get<float>(b.instance.data() + kScaleAt) == s, "drawn at " + num(s));
        check(std::fabs(gap(b)) < 5e-4f, "level ground, height " + num(s) + ": the soles are " + num(gap(b) * 100) + " cm above it");
    }
    shape(5, 1);
    step();
    check(gap(b) == 0, "back at the game's own size the soles are on the ground");
}

void slopes_and_steps() {
    Body own{5}, sized{6}, beast{2000}, big{2001};
    beast.own = big.own = 1.7f;  // a creature the game itself draws larger keeps what the game does with it
    g_drawn = {&own, &sized, &beast, &big};
    for (float s : kSizes) {
        shape(6, s), shape(2001, s);
        step(), step();
        check(get<float>(sized.instance.data() + kScaleAt) == s, "drawn at " + num(s));
        for (double tilt : {0., 5., 9., 15., 30., 44., 50.})
            for (float up : {0.f, .15f, -.1f}) {
                const std::string at = "height " + num(s) + ", ground " + num(tilt) + " degrees, one foot " + num(up) + " up: ";
                check(same(stand(sized, true, tilt, up), stand(own, true, tilt, up)), at + "a player's ground isn't that of the game's size");
                check(same(stand(big, false, tilt, up), stand(beast, false, tilt, up)), at + "a creature's ground isn't that of the game's size");
            }
    }
    shape(6, 1), shape(2001, 1);
}

// Everybody without a shape gets the game's own planes to the bit, also beside one with a shape, and so does the server's
// own copy of a shaped player in a game that hosts.
void others_untouched() {
    Body shaped{5}, plain{6}, beast{2000}, hosted{5};
    beast.own = .8f, hosted.kind = kServer;
    g_drawn = {&shaped, &plain, &beast, &hosted};
    shape(5, 1.25f), shape(2002, 1.3f);
    step(), step();
    for (double tilt : {0., 9., 30.}) {
        for (Body* b : {&plain, &beast, &hosted})
            for (bool biped : {true, false}) {
                const Planes with = stand(*b, biped, tilt);
                std::vector<Link> none;
                none.swap(g_links);
                check(same_bits(with, stand(*b, biped, tilt)), "body " + num(b->id) + " kind " + num(b->kind) + ": the game's own planes");
                none.swap(g_links);
            }
    }
    check(std::fabs(gap(shaped)) < 5e-4f && gap(plain) == 0, "side by side both stand on the ground");
    shape(5, 1), shape(2002, 1);
}

void in_and_out() {
    Body b{5};
    g_drawn = {&b};
    step();
    check(g_links.empty(), "nobody has a shape: no link in the game's code");
    shape(5, 1.2f);
    step();
    check(g_links.size() == 2 && g_rows["visuals.body_feet"] == KILN_CAP_AVAILABLE, "a shape: both links, and the row says so");
    shape(5, 1);
    step();
    check(g_links.empty(), "the last shape is gone: the links are too");
    shape(5, 1.2f);
    step();
    check(g_links.size() == 2 && std::fabs(gap(b)) < 5e-4f, "in again");
    kbs::body_unload();
    check(g_links.empty(), "unloaded: no link stays");
}

void not_on_this_build(const char* why) {
    Body b{5};
    g_drawn = {&b};
    shape(5, 1.2f);
    for (int i = 0; i < 5; ++i) step();
    check(get<float>(b.instance.data() + kScaleAt) == 1.2f, "the size is still drawn");
    check(g_links.empty() && g_rows["visuals.body_feet"] == KILN_CAP_UNAVAILABLE && g_rows["visuals.body_scale"] == KILN_CAP_AVAILABLE,
          "only the feet's row is off");
    check(logged(why), "one line says why");
}

void threads() {  // the game's workers, while shapes come and change
    Body a{5}, b{6};
    g_drawn = {&a, &b};
    shape(5, 1.1f), shape(6, 1.3f);
    step(), step();
    const PlanesFn fn = entry(&feet_planes);
    std::atomic<bool> stop{false};
    std::vector<std::thread> workers;
    for (Body* body : {&a, &b})
        workers.emplace_back([&, body] {
            void* const eval[1] = {body->instance.data()};
            while (!stop.load()) {
                Planes out{};
                fn(eval, &out, nullptr, body->ground.data(), &g_fail);
            }
        });
    for (int i = 0; i < 3000; ++i) shape(5 + i % 2, 1.1f + static_cast<float>(i % 7) * .1f);
    stop.store(true);
    for (auto& w : workers) w.join();
}
}  // namespace

int main(int argc, char** argv) {
    const std::string_view which = argc > 1 ? argv[1] : "";
    g_feature = which != "missing", g_refuse = which == "refused";
    fake_core();
    kbs::body_init(&g_api, 1);
    kbs::body_ready(&g_caps, &g_world);
    if (which == "soles") soles();
    else if (which == "slopes") slopes_and_steps();
    else if (which == "others") others_untouched();
    else if (which == "in_and_out") in_and_out();
    else if (which == "missing") not_on_this_build("WARN visuals: the feet of a body with a shape");
    else if (which == "refused") not_on_this_build("WARN visuals: the feet of a body with a shape");
    else if (which == "threads") threads();
    else return std::fprintf(stderr, "which test?\n"), 2;
    if (g_fail)
        for (const std::string& l : g_log) std::fprintf(stderr, "  log: %s\n", l.c_str());
    std::printf("body feet, %s: %s\n", argv[1], g_fail ? "FAILED" : "ok");
    return g_fail ? 1 : 0;
}
