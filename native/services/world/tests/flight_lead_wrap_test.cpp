// SPDX-License-Identifier: MIT
// flight_lead.cpp in a made-up client world: the types of the real game clients (sigdb/types/client), a render_transform that
// writes what the server sent into each row and then runs the stage, and the game's getComponent. The maths alone:
// flight_lead_test.cpp.
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <future>
#include <map>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "ai_target_builds.h"
#include "../flight_lead_view.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "game_functions/world.g.h"
#include "nlohmann/json.hpp"
#include "services/game_functions_core.h"
#include "services/kiln_client.h"

namespace gf = kiln::gate::functions;
namespace fl = kw::flight_lead;

namespace fake {

constexpr uint32_t kRider = 7, kHorse = 4096, kOther = 5000;

struct Entity {
    std::vector<uint8_t> transform;  // its RenderTransform row
    std::vector<uint8_t> input;      // ClientPlayerInput
    uint32_t parent = 0;             // EntityAttachment
    bool hermite = false;
};
struct Wrap {
    int32_t program = -1;
    KilnWrapStageFn fn = nullptr;
    void* user = nullptr;
};
struct World {
    const KilnTypesApi* types = nullptr;
    uint32_t side = KILN_SIDE_CLIENT, player = kRider, fault = 0;
    uint64_t session = 1;
    bool lifecycle = true;
    KilnResult wrap_answer = KILN_OK;
    uint32_t disabled = KILN_WRAP_OK;
    std::vector<std::string> programs = {"render_transform_init", "render_transform", "render_transform_with_teleport"};
    std::vector<std::string> writes = {"SomethingElse", "RenderTransform"};
    std::map<KilnHandle, Wrap> wraps;
    KilnHandle next = 100;
    int wrapped = 0;
    std::map<uint32_t, Entity> entities;
    std::atomic<int> looked{0};
    bool try_the_lock = false;  // each question to the game: is somebody else let into the table meanwhile?
    int asked = 0, shut_out = 0;
    const void* table = nullptr;
    std::vector<std::string> log;
} w;
alignas(16) uint8_t memory[0x200]{};
double now = 100;

struct Slice {
    std::vector<uint32_t> ids;  // one every 16 bytes, as in the engine
};
thread_local uint32_t t_entity = 0;
thread_local uint64_t t_iter[4]{};

KilnResult KILN_CALL client_state(KilnClientState* out) {
    out->flags = w.player ? static_cast<uint32_t>(KILN_CLIENT_LOCAL_PLAYER) : 0u;
    out->local_player = w.player;
    return KILN_OK;
}
KilnClientApi client{};
KilnApi api{};

}  // namespace fake

namespace kw {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 42;
Layout L{};
Features F{};

void logf(int, const char* text, ...) {
    char line[512];
    va_list v;
    va_start(v, text);
    std::vsnprintf(line, sizeof line, text, v);
    va_end(v);
    fake::w.log.push_back(line);
}
uint32_t fnv1a(std::string_view s, uint32_t h) {
    for (unsigned char c : s) h = (h ^ c) * 0x01000193u;
    return h;
}
uint32_t component_hash(std::string_view name) { return fnv1a(name, fnv1a("keen::ecs::")); }
const KilnTypesApi* program_types() { return fake::w.types; }
bool seh_copy(void* out, const void* source, size_t size) {
    if (!out || !source) return false;
    std::memcpy(out, source, size);
    return true;
}
uint64_t KILN_CALL game_world_session(uint32_t kind) { return kind == KILN_WORLD_CLIENT ? fake::w.session : 0; }
bool game_programs_has_directory(uint32_t kind) { return kind == KILN_WORLD_CLIENT; }
int32_t KILN_CALL game_program_find(uint32_t, KilnStr name) {
    for (size_t i = 0; i < fake::w.programs.size(); ++i)
        if (fake::w.programs[i] == sv(name)) return static_cast<int32_t>(i);
    return -1;
}
int32_t KILN_CALL game_program_list(uint32_t, int32_t, int32_t list, KilnStr* names, uint32_t capacity) {
    if (list != KILN_GAME_LIST_WRITE) return -1;
    for (size_t i = 0; i < fake::w.writes.size() && i < capacity; ++i) names[i] = kstr(fake::w.writes[i]);
    return static_cast<int32_t>(fake::w.writes.size());
}
KilnResult KILN_CALL game_program_wrap(KilnOwner, uint32_t kind, int32_t program, int32_t stage, int32_t, KilnWrapStageFn fn, void* user,
                                       KilnHandle* out) {
    if (fake::w.wrap_answer != KILN_OK) return fake::w.wrap_answer;
    if (kind != KILN_WORLD_CLIENT || stage != KILN_WRAP_AFTER) return KILN_ERR_INVALID_ARGUMENT;
    *out = fake::w.next++;
    fake::w.wraps[*out] = {program, fn, user};
    ++fake::w.wrapped;
    return KILN_OK;
}
KilnResult KILN_CALL game_program_unwrap(KilnHandle wrap) { return fake::w.wraps.erase(wrap) ? KILN_OK : KILN_ERR_NOT_FOUND; }
KilnResult KILN_CALL game_wrap_info(KilnHandle wrap, KilnGameWrapInfo* out) {
    if (!fake::w.wraps.count(wrap)) return KILN_ERR_NOT_FOUND;
    out->state = KILN_WRAP_ACTIVE;
    out->disabled = fake::w.disabled;
    return KILN_OK;
}
KilnResult KILN_CALL game_slice_iterate(KilnGameSlice* slice, KilnSliceEntityFn each, void* user) {
    ++fake::w.looked;
    const auto& ids = static_cast<const fake::Slice*>(slice->internal)->ids;
    for (uint32_t row = 0; row < slice->count; ++row) {
        fake::t_entity = ids[row * 4];
        if (each(fake::t_iter, row, fake::t_entity, user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL game_slice_slot(KilnGameSlice*, const uint64_t*, int32_t list, int32_t i, uint32_t* size, uint8_t* writable) {
    if (list != KILN_GAME_LIST_WRITE || i < 0 || static_cast<size_t>(i) >= fake::w.writes.size() || fake::w.writes[size_t(i)] != "RenderTransform")
        return nullptr;
    auto& row = fake::w.entities.at(fake::t_entity).transform;
    *size = static_cast<uint32_t>(row.size());
    *writable = 1;
    return row.data();
}

}  // namespace kw

namespace {

using fake::w;
using fl::Pose;

int g_checks = 0, g_failures = 0;
void check(bool ok, const char* what) {
    ++g_checks;
    if (ok) return;
    ++g_failures;
    std::fprintf(stderr, "FAIL: %s\n", what);
}

aibuilds::Build load(const std::filesystem::path& path) {
    std::ifstream in(path);
    nlohmann::json doc;
    in >> doc;
    aibuilds::Build out;
    for (const auto& t : doc.at("types")) {
        aibuilds::Node node{t.at("qualifiedName"), t.at("kind").get<uint8_t>(), t.at("size"), t.value("inner", ""), {}};
        if (t.contains("fields"))
            for (const auto& f : t.at("fields")) node.fields.push_back({f.at("name"), f.at("offset"), f.at("type")});
        out.add(std::move(node));
    }
    return out;
}

aibuilds::Build g_build;
uint32_t g_input_size = 0, g_view = 0, g_stick = 0;
std::unique_ptr<kiln::gate::GameFunctionsCore> g_core;
gf::ScopedFake g_component;

const fl::Table& table() { return *static_cast<const fl::Table*>(w.table); }

Pose pose_of(uint32_t entity) {
    Pose p{};
    std::memcpy(&p, w.entities[entity].transform.data(), sizeof p);
    return p;
}
Pose level(double heading = 0, double x = 0) {
    Pose p{};
    p.at[0] = static_cast<int64_t>(x * fl::kMetre), p.at[1] = static_cast<int64_t>(100 * fl::kMetre);
    fl::put(fl::about({0, 1, 0}, heading), p.turn);
    return p;
}
bool same(const Pose& a, const Pose& b) { return std::memcmp(&a, &b, sizeof a) == 0; }

void steer(float side, double yaw = 0, double pitch = 0) {
    auto& input = w.entities[fake::kRider].input;
    input.assign(g_input_size, 0);
    const float stick[2] = {side, 1};
    float view[4];
    fl::put(fl::mul(fl::about({0, 1, 0}, yaw), fl::about({1, 0, 0}, -pitch)), view);
    std::memcpy(input.data() + g_stick, stick, sizeof stick);
    std::memcpy(input.data() + g_view, view, sizeof view);
}

fl::Hint hint() {
    fl::Hint h;
    h.bank = 15, h.nose = 8, h.most_bank = 45, h.most_climb = 30, h.most_dive = 40, h.view_for_full_bank = 35, h.answer = 0.5f, h.ease = 0.3f;
    h.pivot[1] = 1.5f;
    return h;
}
KilnResult tell(uint32_t what = fl::kLeads, uint32_t body = fake::kHorse, uint32_t rider = fake::kRider) {
    const fl::Hint h = hint();
    return table().tell(rider, body, what, &h, 0.2f);
}
fl::Reading reading() {
    fl::Reading r{};
    r.size = sizeof r;
    check(table().read(&r) == KILN_OK, "the reading answers");
    return r;
}

// The program of the game: every row anew from what the server sent, then the stages.
void draw(const std::map<uint32_t, Pose>& sent, const char* program = "render_transform", uintptr_t storage = 0) {
    fake::Slice ids;
    for (const auto& [id, pose] : sent) {
        auto& row = w.entities[id].transform;
        row.resize(176, 0xAB);
        std::memcpy(row.data(), &pose, sizeof pose);
        ids.ids.insert(ids.ids.end(), {id, 0, 0, 0});
    }
    uintptr_t job = storage ? storage : kw::storage_of(reinterpret_cast<uintptr_t>(fake::memory));
    kw::ProgramCtx ctx{reinterpret_cast<uint8_t*>(&job), 0, 0};
    KilnGameSlice slice{};
    slice.size = sizeof slice;
    slice.world_kind = KILN_WORLD_CLIENT;
    slice.program_ctx = reinterpret_cast<KilnProgramCtx*>(&ctx);
    slice.count = static_cast<uint32_t>(sent.size());
    slice.entity_ids = ids.ids.data();
    slice.entity_stride = 16;
    slice.stage = KILN_WRAP_AFTER;
    slice.internal = &ids;
    const int32_t index = kw::game_program_find(KILN_WORLD_CLIENT, kw::kstr(program));
    for (const auto& [handle, wrap] : std::map(w.wraps))
        if (wrap.program == index) wrap.fn(&slice, wrap.user);
}

// `frames` at 60 a second; the horse stays level: whatever it leans is the lead.
double fly(int frames, const Pose& at = level()) {
    double most = 0;
    for (int i = 0; i < frames; ++i) {
        fake::now += 1 / 60.0;
        fl::pre();
        draw({{3, level(5, 9)}, {fake::kHorse, at}, {fake::kOther, level(9, 50)}});
        fl::Turn q;
        check(fl::turn_of(pose_of(fake::kHorse).turn, &q), "the horse has a sound rotation");
        most = std::max(most, std::abs(fl::attitude(q).bank));
        check(same(pose_of(3), level(5, 9)) && same(pose_of(fake::kOther), level(9, 50)), "nobody else is touched");
        for (size_t b = sizeof(Pose); b < 176; ++b) check(w.entities[fake::kHorse].transform[b] == 0xAB, "only the place and the rotation are written");
    }
    return most;
}

void boot(const KilnTypesApi* types) {
    fl::shutdown();
    w.types = types;
    w.side = KILN_SIDE_CLIENT, w.player = fake::kRider, w.fault = 0, w.lifecycle = true;
    w.wrap_answer = KILN_OK, w.disabled = KILN_WRAP_OK;
    w.programs = {"render_transform_init", "render_transform", "render_transform_with_teleport"};
    w.writes = {"SomethingElse", "RenderTransform"};
    w.entities.clear(), w.log.clear();
    w.wrapped = 0, w.looked = 0;
    w.entities[fake::kRider].parent = fake::kHorse;
    w.entities[fake::kHorse].hermite = true;
    steer(0);
    fl::ready();
    KilnWorldEvent start{};
    start.size = sizeof start, start.kind = KILN_WORLD_CLIENT, start.event = KILN_WORLD_STARTED;
    fl::world_event(&start);
}

void setup(const std::filesystem::path& types) {
    fake::client.header = {sizeof fake::client, KILN_CLIENT_VERSION};
    fake::client.state = &fake::client_state;
    fake::api.size = sizeof fake::api;
    fake::api.abi_version = KILN_ABI_VERSION;
    fake::api.side = []() -> uint32_t { return w.side; };
    fake::api.feature = [](KilnStr name) { return kw::sv(name) == "world.lifecycle" && w.lifecycle; };
    fake::api.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_CLIENT ? reinterpret_cast<uintptr_t>(fake::memory) : 0; };
    fake::api.service = [](KilnStr name, uint32_t) -> const void* { return kw::sv(name) == KILN_CLIENT_SERVICE ? &fake::client : nullptr; };
    fake::api.register_service = [](KilnOwner, KilnStr name, const void* t) -> KilnResult {
        if (kw::sv(name) == fl::kService) w.table = t;
        return KILN_OK;
    };
    kw::g_api = &fake::api;
    kw::F.programs = true;
    kw::L.world_storage = 0x100;
    fl::clock = [] { return fake::now; };

    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_CLIENT;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) { return *out = 0x2000, true; };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        return *out = 1, KILN_OK;
    };
    g_core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    gf::bind(g_core->table());
    g_component = gf::world::getComponent::set_fake(
        g_core->table(), [](void* result, void*, uint32_t hash, uint32_t entity) -> gf::CallResult<void*> {
            auto* out = static_cast<kw::Slice*>(result);
            *out = kw::Slice{};
            if (w.fault && hash == w.fault) return {KILN_GF_ERR_FAULTED, nullptr};
            if (w.try_the_lock) {
                static std::vector<std::future<void>> late;  // one that is shut out ends after this call
                auto answer = std::async(std::launch::async, [] { fl::Reading r{}; r.size = sizeof r, (void)table().read(&r); });
                ++w.asked;
                if (answer.wait_for(std::chrono::seconds(2)) != std::future_status::ready) ++w.shut_out, late.push_back(std::move(answer));
            }
            const auto it = w.entities.find(entity);
            if (it == w.entities.end()) return {KILN_OK, result};
            static thread_local uint32_t attachment[11];
            if (hash == kw::component_hash("ClientPlayerInput") && !it->second.input.empty()) {
                out->ptr = it->second.input.data(), out->size = it->second.input.size();
            } else if (hash == kw::component_hash("EntityAttachment") && it->second.parent) {
                attachment[0] = it->second.parent;
                out->ptr = attachment, out->size = sizeof attachment;
            } else if (hash == kw::component_hash("HermiteInterpolation") && it->second.hermite) {
                out->ptr = attachment, out->size = 4;
            }
            return {KILN_OK, result};
        });

    g_build = load(types / "client" / "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6.json");
    const auto at = [](const char* type, const char* field) { return uint32_t(g_build.field(type, field)->offset); };
    g_input_size = g_build.find("keen::ecs::ClientPlayerInput")->size;
    const uint32_t data = at("keen::ecs::ClientPlayerInput", "data");
    g_view = data + at("keen::ecs::ClientPlayerInputData", "camera") + at("keen::ecs::ClientCamera", "orientation");
    g_stick = data + at("keen::ecs::ClientPlayerInputData", "movementStick");
    check(g_view == 0x38 && g_stick == 0x2b8, "the view and the stick are where the game's code of client 27410447 writes them");
}

void a_ride(const KilnTypesApi* types) {
    boot(types);
    check(w.table && w.log.empty(), "it is there and says nothing");
    check(fly(60) == 0 && w.wrapped == 0 && w.looked == 0 && reading().state == fl::kNone, "without a lead there is no stage in the frame");

    check(tell() == KILN_OK && fl::pre() && w.wraps.size() == 2, "a lead puts its stages in and says that they are new");
    check(!fl::pre(), "once");
    fly(30);
    check(same(pose_of(fake::kHorse), level()), "a rider who steers nothing gets the game's own pose");
    steer(1);
    check(fly(24) > 8, "the horse leans with the key");
    const fl::Reading on = reading();
    check(on.state == fl::kOn && on.bank > 5 && on.rider == fake::kRider && on.body == fake::kHorse, "the reading says how far");
    check(std::abs(on.delay - (0.2 + 0.1)) < 0.001, "ping, the server's step and what the game draws behind");

    // kiln.camera sees the server's flight
    Pose body = pose_of(fake::kHorse);
    check(!same(body, level()) && table().without(fake::kHorse, &body) == 1 && same(body, level()), "without: the horse as the server has it");
    const Pose drawn = pose_of(fake::kHorse);
    Pose rider = drawn;  // hangs on it, 2 m up
    fl::Turn q;
    (void)fl::turn_of(drawn.turn, &q);
    const fl::Vec up = fl::rotate(q, {0, 2, 0});
    rider.at[0] += int64_t(up.x * fl::kMetre), rider.at[1] += int64_t(up.y * fl::kMetre), rider.at[2] += int64_t(up.z * fl::kMetre);
    check(table().without(fake::kRider, &rider) == 1 && std::abs(double(rider.at[0])) / fl::kMetre < 0.001 &&
              std::abs(double(rider.at[1]) / fl::kMetre - 102) < 0.001, "and the rider above it");
    Pose other = level(9, 50), elsewhere = level(0, 500);
    check(table().without(fake::kOther, &other) == 0 && same(other, level(9, 50)), "nobody else changes");
    check(table().without(fake::kHorse, &elsewhere) == 0 && same(elsewhere, level(0, 500)), "nor a pose that wasn't drawn here");
    check(table().without(fake::kRider, &elsewhere) == 0 && same(elsewhere, level(0, 500)), "nor a rider far away from it");

    // The game is asked with no lock held: whoever wants the table meanwhile gets in
    tell(fl::kOver), fly(80), tell();
    w.asked = w.shut_out = 0, w.try_the_lock = true;
    fl::pre();
    w.try_the_lock = false;
    check(w.asked >= 3 && w.shut_out == 0, "the game is never called with the lock held");
    steer(0), fly(20), steer(1), fly(24);
    check(!same(pose_of(fake::kHorse), level()), "and on it goes");

    // The program with the teleport writes the same row: the stage there does the same
    fake::now += 1 / 60.0;
    draw({{fake::kHorse, level()}}, "render_transform_with_teleport");
    check(!same(pose_of(fake::kHorse), level()), "a mount in the other program leans too");
    // Another storage is a prediction of the world
    fake::now += 1 / 60.0;
    draw({{fake::kHorse, level()}}, "render_transform", 0x1234);
    check(same(pose_of(fake::kHorse), level()), "a predicted world is left alone");
}

void let_go(const KilnTypesApi* types) {
    // The mod's switch, the server that holds it back, and a server that says nothing more
    for (const int how : {0, 1, 2, 3}) {
        boot(types);
        tell();
        fly(20);
        steer(1);
        fly(14);
        fl::Turn q;
        (void)fl::turn_of(pose_of(fake::kHorse).turn, &q);
        const double before = fl::attitude(q).bank;
        check(before > 5, "it leans ahead");
        if (how == 0) check(tell(fl::kOver) == KILN_OK, "over");
        if (how == 1) check(tell(fl::kHeld) == KILN_OK, "held");
        if (how == 2) w.entities[fake::kRider].parent = 0;           // off its back
        if (how == 3) w.entities[fake::kRider].parent = fake::kOther;  // on another one
        const double next = fly(1);
        check(next > before - 4, "it doesn't fall back in one frame");
        check(reading().state == (how == 0 ? fl::kNone : fl::kWaits), "the reading says that it waits or is off");
        fly(60);
        check(same(pose_of(fake::kHorse), level()), "a second later it is the game's own pose");
        if (how == 0) check(w.wraps.empty(), "and the stages are out");
        if (how == 1) {
            for (int i = 0; i < 4; ++i) fly(60), tell(fl::kHeld);
            check(w.wraps.empty() && reading().state == fl::kWaits, "a lead that is held for long costs no stage");
            tell();
            steer(0);
            fly(20);
            steer(-1);
            check(w.wraps.size() == 2 && fly(24) > 5, "in the air again it leads again");
        }
        if (how > 1) {
            fly(60 * 5);
            check(w.wraps.empty() && reading().state == fl::kNone, "five seconds without a word: gone");
        }
        steer(1);
        check(how == 1 || fly(60) == 0, "and stays gone");
    }

    boot(types);
    tell();
    fly(20);
    steer(1);
    for (int i = 0; i < 3; ++i) fly(60), tell();
    check(reading().state == fl::kOn, "told again it goes on");
    steer(-1);
    for (int i = 0; i < 60 * 6; ++i) steer(i / 20 % 2 ? 1.f : -1.f), fly(1);
    check(same(pose_of(fake::kHorse), level()) && w.wraps.empty(), "the server fell silent: eased off and out");
}

void worlds(const KilnTypesApi* types) {
    boot(types);
    tell();
    fly(20);
    steer(1);
    fly(14);
    KilnWorldEvent stop{};
    stop.size = sizeof stop, stop.kind = KILN_WORLD_CLIENT, stop.event = KILN_WORLD_STOPPING;
    fl::world_event(&stop);
    draw({{fake::kHorse, level()}});
    check(same(pose_of(fake::kHorse), level()) && reading().state == fl::kNone, "a world that closes takes everything with it");
    Pose p = level();
    check(table().without(fake::kHorse, &p) == 0, "nothing to take away either");
    KilnWorldEvent start = stop;
    start.event = KILN_WORLD_STARTED;
    w.session = 2;
    fl::world_event(&start);
    check(w.wraps.empty() && fly(60) == 0, "the same number in the next world is somebody else");
    tell();
    steer(0);
    fly(20);
    steer(1);
    check(fly(24) > 5, "and a new lead works there");
    fl::shutdown();
    check(w.wraps.empty(), "unloaded: no stage left");
}

void missing_things() {
    const auto off = [](const char* what, auto change) {
        aibuilds::Build b = g_build;
        boot(aibuilds::serve(b));
        change(b);
        fl::ready();
        check(tell() == KILN_ERR_UNAVAILABLE && reading().state == fl::kUnavailable && w.log.size() == 1, what);
        steer(1);
        check(fly(30) == 0 && w.wraps.empty(), what);
    };
    const auto rename = [](aibuilds::Build& b, const char* type, const char* field) { b.field(type, field)->name = "gone"; };
    off("no stick", [&](auto& b) { rename(b, "keen::ecs::ClientPlayerInputData", "movementStick"); });
    off("no view", [&](auto& b) { rename(b, "keen::ecs::ClientCamera", "orientation"); });
    off("no transform", [&](auto& b) { rename(b, "keen::ecs::RenderTransform", "transform"); });
    off("a transform that begins elsewhere", [&](auto& b) { b.field("keen::WorldTransform", "orientation")->offset = 28; });
    off("no parent", [&](auto& b) { rename(b, "keen::ecs::EntityAttachment", "attachedToEntityId"); });
    off("no lifecycle", [&](auto&) { w.lifecycle = false; });
    off("no types", [&](auto&) { w.types = nullptr; });

    // What only shows with a lead
    const auto stops = [](const char* what, auto change) {
        boot(aibuilds::serve(g_build));
        change();
        tell();
        steer(1);
        fly(2);
        check(w.log.size() == 1 && w.wraps.empty() && reading().state == fl::kUnavailable, what);
        fly(30);
        check(same(pose_of(fake::kHorse), level()) && w.log.size() == 1, what);
    };
    stops("no such program", [] { w.programs[1] = "renamed"; });
    stops("a program that doesn't write it", [] { w.writes = {"SomethingElse"}; });
    stops("a wrap that is refused", [] { w.wrap_answer = KILN_ERR_UNAVAILABLE; });
    stops("a stage that was stopped", [] { w.disabled = KILN_WRAP_BUDGET; });
    stops("a fault in the input", [] { w.fault = kw::component_hash("ClientPlayerInput"); });

    boot(aibuilds::serve(g_build));
    w.programs.pop_back();
    tell(), fly(20), steer(1);
    check(fly(24) > 5 && w.wraps.size() == 1, "without the program for teleports the other one does it");

    boot(aibuilds::serve(g_build));
    w.entities[fake::kRider].input.clear();
    tell();
    check(fly(30) == 0 && reading().state == fl::kNoInput && w.log.empty(), "a rider without an input: nothing, and it says so");
    w.player = 0;
    check(fly(30) == 0 && reading().state == fl::kWaits, "no player yet");

    boot(aibuilds::serve(g_build));
    tell(fl::kLeads, fake::kOther, 99);
    steer(1);
    check(fly(30) == 0, "somebody else's ride isn't drawn here");

    boot(aibuilds::serve(g_build));
    fl::Hint bad = hint();
    bad.bank = NAN;
    check(table().tell(fake::kRider, fake::kHorse, fl::kLeads, &bad, 0) == KILN_ERR_INVALID_ARGUMENT &&
              table().tell(0, fake::kHorse, fl::kOver, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT &&
              table().tell(fake::kRider, fake::kHorse, 9, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT, "unsound words are refused");
    check(fl::pre() == false && w.wraps.empty(), "and change nothing");
    for (uint32_t body = 1; body < 200; ++body) (void)tell(fl::kLeads, body);
    fly(5);
    check(reading().state != fl::kUnavailable, "a flood of mounts is no harm");

    w.side = KILN_SIDE_SERVER;
    w.log.clear();
    fl::ready();
    check(tell() == KILN_ERR_UNAVAILABLE && w.log.empty(), "a server has none of it, without a word");
}

// The frame's workers, the camera, the mod's reading and the network at the same time.
void at_once() {
    boot(aibuilds::serve(g_build));
    fl::clock = [] {
        static std::atomic<int> ticks{0};
        return 1000 + ticks.fetch_add(1) / 2000.0;
    };
    tell();
    fl::pre();
    steer(1);
    fl::pre();
    std::atomic<bool> stop{false};
    std::vector<std::thread> threads;
    threads.emplace_back([&] {
        for (Pose p = level(); !stop; p = level()) (void)table().without(fake::kRider, &p), (void)reading();
    });
    threads.emplace_back([&] {
        for (int i = 0; !stop; ++i) (void)tell(i % 3 ? fl::kLeads : fl::kHeld);
    });
    for (int i = 0; i < 400; ++i) {
        fl::pre();
        std::thread worker([&] { draw({{fake::kHorse, level()}}); });
        worker.join();
    }
    stop = true;
    for (auto& t : threads) t.join();
    check(true, "no two of them in each other's way");
    fl::clock = [] { return fake::now; };
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) return std::fprintf(stderr, "usage: %s sigdb/types\n", argv[0]), 2;
    setup(argv[1]);
    a_ride(aibuilds::serve(g_build));
    let_go(aibuilds::serve(g_build));
    worlds(aibuilds::serve(g_build));
    missing_things();
    at_once();
    // Every client Kiln knows has the fields where this looks for them
    int builds = 0;
    for (const auto& file : std::filesystem::directory_iterator(std::filesystem::path(argv[1]) / "client")) {
        if (file.path().extension() != ".json") continue;
        aibuilds::Build b = load(file.path());
        boot(aibuilds::serve(b));
        check(tell() == KILN_OK, file.path().filename().c_str());
        fl::shutdown();
        ++builds;
    }
    check(builds >= 5, "all game clients");
    fl::shutdown();
    std::printf("flight_lead in the frame: %d checks, %d failed\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
