// SPDX-License-Identifier: MIT
// This screen's creature graphs (anim_screen.cpp): the Before stage on client_update_animation_graph_2 that writes the
// numbers mods show and reads what the graph has, with a fake client world. The game fills the component anew each step in
// some of these and only on a change in others: both must give the server's value back. The program lists the component
// among what it writes, as in client 27410447.
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <set>
#include <vector>

#include "../anim_screen.cpp"

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;
void logf(int, const char*, ...) {}
}  // namespace kcr

namespace {
int failures = 0, checks = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++checks;                                                    \
        if (!(c)) {                                                  \
            ++failures;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

constexpr uint32_t kOffNumbers = 16, kOffState = 556, kOffRetrigger = 560, kPlaces = 16;
constexpr uint32_t kTurn = 0x11u, kSlope = 0x22u, kServer = 0x33u, kOther = 0x44u;
constexpr uint32_t kIdle = 0x1490bed7u, kRear = 0x55u;
constexpr KilnOwner kModA = 5, kModB = 6;

struct Entity {
    uint8_t comp[592] = {};
    uint32_t generation = 1;
    uint32_t state = kIdle, retrigger = 0;
    std::vector<std::pair<uint32_t, float>> server;  // what the server sends for it
    void fill() {                                    // the game's own write of the component
        std::memset(comp + kOffNumbers, 0, kPlaces * 8);
        for (uint32_t i = 0; i < server.size(); ++i) {
            std::memcpy(comp + kOffNumbers + i * 8, &server[i].first, 4);
            std::memcpy(comp + kOffNumbers + i * 8 + 4, &server[i].second, 4);
        }
        std::memcpy(comp + kOffState, &state, 4);
        std::memcpy(comp + kOffRetrigger, &retrigger, 4);
    }
    std::vector<std::pair<uint32_t, float>> numbers() const {
        std::vector<std::pair<uint32_t, float>> out;
        for (uint32_t i = 0; i < kPlaces; ++i) {
            uint32_t h = 0;
            float v = 0;
            std::memcpy(&h, comp + kOffNumbers + i * 8, 4);
            std::memcpy(&v, comp + kOffNumbers + i * 8 + 4, 4);
            if (!h) break;
            out.emplace_back(h, v);
        }
        return out;
    }
    float number(uint32_t id) const {
        for (const auto& [h, v] : numbers())
            if (h == id) return v;
        return -999;
    }
};

struct Fake {
    std::map<KilnEntity, Entity> ents;
    uint32_t side = KILN_SIDE_CLIENT;
    bool directory = true, refl_ok = true, refills = true;
    int wrap_state = -1;
    int32_t wrap_stage = -1, wrap_priority = 0;
    uint32_t wrap_kind = 99;
    KilnWrapStageFn stage_fn = nullptr;
    KilnTickFn pre_fn = nullptr;
    KilnWorldEventFn world_fn = nullptr;
    int64_t now = 1'000'000'000;
    KilnResult open_rc = KILN_OK;   // not OK: kiln.world cannot tell whether a creature is there
    std::set<KilnEntity> no_slot;   // the iterator gives no component for these
    int iterations = 0, rows = 0;   // what the stage made the game's iterator do
    bool locked_in_game = false;    // a call into kiln.world came with the lock held
} g;

int64_t fake_now() { return g.now; }

}  // namespace

namespace kcr {
bool type_info(std::string_view qname, TypeInfo* out, std::string* err) {
    uint32_t size = 0;
    if (qname == "keen::ecs::ClientAnimationGraphInput") size = 592;
    if (qname == "keen::AnimationGraphFloatInput") size = 8;
    if (!g.refl_ok || !size) {
        if (err) *err = "missing type";
        return false;
    }
    out->qname = std::string(qname);
    out->size = size;
    out->record = 1;
    return true;
}
bool field_layout(const TypeInfo& t, std::string_view name, uint32_t* offset, uint32_t* size) {
    auto at = [&](uint32_t o, uint32_t n) {
        *offset = o;
        *size = n;
        return true;
    };
    if (t.qname == "keen::AnimationGraphFloatInput") return name == "hash" ? at(0, 4) : name == "value" ? at(4, 4) : false;
    if (name == "animationInputs.floatInputs") return at(kOffNumbers, kPlaces * 8);
    if (name == "animationStateId") return at(kOffState, 4);
    if (name == "retriggerCount") return at(kOffRetrigger, 4);
    return false;
}
}  // namespace kcr

namespace {
using namespace kcr;

int32_t KILN_CALL f_program_find(uint32_t kind, KilnStr name) {
    return kind == KILN_WORLD_CLIENT && g.directory && sv(name) == "client_update_animation_graph_2" ? 42 : -1;
}
int32_t KILN_CALL f_program_list(uint32_t, int32_t index, int32_t list, KilnStr* names, uint32_t cap) {
    static const char* write[] = {"CurrentEntityId", "ClientAnimationGraphInput"};
    if (index != 42 || list != KILN_GAME_LIST_WRITE) return 0;
    for (uint32_t i = 0; i < 2 && i < cap; ++i) names[i] = kstr(write[i]);
    return 2;
}
KilnResult KILN_CALL f_wrap(KilnOwner, uint32_t kind, int32_t, int32_t st, int32_t prio, KilnWrapStageFn fn_, void*, KilnHandle* out) {
    g.wrap_state = KILN_WRAP_PENDING;
    g.wrap_kind = kind;
    g.wrap_stage = st;
    g.wrap_priority = prio;
    g.stage_fn = fn_;
    *out = 9;
    return KILN_OK;
}
KilnResult KILN_CALL f_wrap_info(KilnHandle h, KilnGameWrapInfo* out) {
    if (h != 9 || g.wrap_state < 0) return KILN_ERR_NOT_FOUND;
    out->state = static_cast<uint32_t>(g.wrap_state);
    out->disabled = KILN_WRAP_OK;
    out->detail[0] = 0;
    return KILN_OK;
}
struct FakeSlice {
    KilnGameSlice s{};
    std::vector<KilnEntity> ids;
    std::vector<uint32_t> list;  // as the engine's: an id every 16 bytes
};
void see_lock() {
    if (!kcr::g_screen_mu.try_lock()) g.locked_in_game = true;
    else kcr::g_screen_mu.unlock();
}
KilnResult KILN_CALL f_slice_iterate(KilnGameSlice* s, KilnSliceEntityFn each, void* user) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    ++g.iterations;
    for (uint32_t row = 0; row < fs->ids.size(); ++row) {
        ++g.rows;
        see_lock();
        uint64_t iter[2] = {row, 0};
        if (each(iter, row, fs->ids[row], user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL f_slice_slot(KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size, uint8_t* writable) {
    auto* fs = reinterpret_cast<FakeSlice*>(s);
    see_lock();
    if (list != KILN_GAME_LIST_WRITE || i != 1 || g.no_slot.contains(fs->ids[iter[0]])) return nullptr;
    Entity& x = g.ents[fs->ids[iter[0]]];
    *size = sizeof x.comp;
    *writable = 1;
    return x.comp;
}
KilnResult KILN_CALL f_entity_open(KilnOwner, uint64_t, uint32_t kind, uint64_t, KilnEntity e, KilnObjectRef* out) {
    see_lock();
    if (g.open_rc != KILN_OK) return g.open_rc;
    const auto it = g.ents.find(e);
    if (kind != KILN_WORLD_CLIENT || it == g.ents.end()) return KILN_ERR_NOT_FOUND;
    out->entity = e;
    out->generation = it->second.generation;
    return KILN_OK;
}

KilnWorldApi g_world_api{};
KilnApi g_core{};
const void* KILN_CALL a_service(KilnStr name, uint32_t) { return sv(name) == KILN_WORLD_SERVICE ? &g_world_api : nullptr; }
uint32_t KILN_CALL a_side() { return g.side; }
KilnResult KILN_CALL a_world_tick(KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn_, void*, KilnHandle* h) {
    if (kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE) g.pre_fn = fn_;
    *h = 2;
    return KILN_OK;
}
KilnResult KILN_CALL a_world(KilnOwner, KilnWorldEventFn fn_, void*, KilnHandle* h) {
    g.world_fn = fn_;
    *h = 3;
    return KILN_OK;
}

void fresh(uint32_t side = KILN_SIDE_CLIENT) {
    g = Fake{};
    g.side = side;
    kcr::g_screen.clear();
    kcr::g_screen_step = 1;
    kcr::g_screen_from = 0;
    kcr::g_screen_wrap = 0;
    kcr::g_screen_list = kcr::g_screen_slot = -1;
    kcr::g_screen_tried = false;
    kcr::g_screen_off_numbers = -1;
    kcr::g_screen_why = nullptr;
    kcr::g_screen_missed = kcr::g_screen_reached = false;
    kcr::SW = nullptr;
    kcr::g_screen_now = &fake_now;
    g_world_api = KilnWorldApi{};
    g_world_api.header.size = sizeof g_world_api;
    g_world_api.game_program_find = &f_program_find;
    g_world_api.game_program_list = &f_program_list;
    g_world_api.game_program_wrap = &f_wrap;
    g_world_api.game_wrap_info = &f_wrap_info;
    g_world_api.game_slice_iterate = &f_slice_iterate;
    g_world_api.game_slice_slot = &f_slice_slot;
    g_world_api.entity_open = &f_entity_open;
    g_core = KilnApi{};
    g_core.size = sizeof g_core;
    g_core.service = &a_service;
    g_core.side = &a_side;
    g_core.subscribe_world_tick = &a_world_tick;
    g_core.subscribe_world = &a_world;
    g_api = &g_core;
    anim_screen_init(&g_core);
}

// One client step: the game fills the graph inputs (each step, or only on a change), the Pre, the program with our stage.
void frame(std::vector<KilnEntity> ids, bool changed = false) {
    g.now += 16'000'000;
    for (KilnEntity e : ids)
        if (g.refills || changed) g.ents[e].fill();
    if (g.pre_fn) g.pre_fn(nullptr, nullptr);
    if (g.wrap_state == KILN_WRAP_PENDING) g.wrap_state = KILN_WRAP_ACTIVE;
    FakeSlice fs{};
    fs.ids = ids;
    fs.s.size = sizeof fs.s;
    fs.s.world_kind = KILN_WORLD_CLIENT;
    fs.s.count = static_cast<uint32_t>(ids.size());
    for (KilnEntity e : ids) fs.list.insert(fs.list.end(), {e, 0xdeadu, 0xdeadu, 0xdeadu});
    fs.s.entity_ids = fs.list.empty() ? nullptr : fs.list.data();
    fs.s.entity_stride = 16;
    if (g.stage_fn && g.wrap_state == KILN_WRAP_ACTIVE) g.stage_fn(&fs.s, nullptr);
}

struct Got {
    KilnResult rc;
    KilnCreatureScreenGraph g;
};
Got screen(KilnEntity e, uint32_t input = 0) {
    Got got{};
    got.g.size = sizeof got.g;
    got.rc = graph_screen_get_api(e, input, &got.g);
    return got;
}
KilnResult show(KilnOwner owner, KilnEntity e, uint32_t input, float value) {
    KilnStr why{};
    return graph_input_show_api(owner, e, input, value, &why);
}

void test_only_a_client() {
    fresh(KILN_SIDE_SERVER);
    KilnStr why{};
    CHECK(graph_input_show_api(kModA, 7, kTurn, 1, &why) == KILN_ERR_UNAVAILABLE);
    CHECK(sv(why).find("game client") != std::string_view::npos);
    CHECK(screen(7).rc == KILN_ERR_UNAVAILABLE);
    CHECK(!g.pre_fn);
}

void test_show_over_the_servers_and_hide(bool refills) {
    fresh();
    g.refills = refills;
    g.ents[7].server = {{kServer, 0.25f}};
    frame({7}, true);
    CHECK(!g.stage_fn);  // nothing is asked of the program until a mod wants it
    CHECK(show(kModA, 7, kServer, 0.75f) == KILN_OK);
    CHECK(show(kModA, 7, kSlope, -1.0f) == KILN_OK);
    CHECK(!g.locked_in_game);
    frame({7});
    CHECK(!g.locked_in_game);
    CHECK(g.wrap_kind == KILN_WORLD_CLIENT && g.wrap_stage == KILN_WRAP_BEFORE && g.wrap_priority == INT32_MIN);
    CHECK(g.ents[7].number(kServer) == 0.75f && g.ents[7].number(kSlope) == -1.0f);
    frame({7});
    CHECK(g.ents[7].numbers().size() == 2);  // never a second place for one number
    // the server says something new while it is shown: the shown value stays, and the new one is what comes back
    g.ents[7].server = {{kServer, 0.5f}};
    frame({7}, true);
    CHECK(g.ents[7].number(kServer) == 0.75f && g.ents[7].number(kSlope) == -1.0f);
    CHECK(graph_input_hide_api(kModA, 7, 0) == KILN_OK);
    CHECK(graph_input_hide_api(kModA, 7, 0) == KILN_ERR_NOT_FOUND);
    frame({7});
    CHECK(g.ents[7].number(kServer) == 0.5f);
    CHECK(g.ents[7].numbers().size() == 1);  // the place it did not have is empty again
}

void test_hide_keeps_the_numbers_after_it() {
    fresh();
    g.refills = false;
    g.ents[7].fill();
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    CHECK(show(kModA, 7, kSlope, 2) == KILN_OK);
    frame({7});
    CHECK(graph_input_hide_api(kModA, 7, kTurn) == KILN_OK);
    frame({7});
    CHECK(g.ents[7].numbers().size() == 1 && g.ents[7].number(kSlope) == 2);  // no empty place before the slope hides it
}

// The server comes to the very value that is shown: hiding it must not bring back what the server had before that.
void test_hide_when_the_server_has_the_same_value(bool refills) {
    fresh();
    g.refills = refills;
    g.ents[7].server = {{kServer, 0}};
    g.ents[7].fill();
    CHECK(show(kModA, 7, kServer, 1) == KILN_OK);
    frame({7});
    g.ents[7].server = {{kServer, 1}};
    frame({7}, true);
    frame({7});
    CHECK(graph_input_hide_api(kModA, 7, kServer) == KILN_OK);
    frame({7});
    CHECK(g.ents[7].number(kServer) == 1);
}

void test_every_place_taken(bool refills) {
    fresh();
    g.refills = refills;
    for (uint32_t i = 0; i < kPlaces; ++i) g.ents[7].server.emplace_back(0x100 + i, static_cast<float>(i));
    g.ents[7].fill();
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    CHECK(show(kModA, 7, 0x103, -3) == KILN_OK);
    CHECK(screen(7).g.waiting == 1);
    for (int i = 0; i < 3; ++i) {
        frame({7});
        CHECK(g.ents[7].number(kTurn) == -999 && g.ents[7].number(0x103) == -3);
        CHECK(screen(7, kTurn).rc == KILN_OK && screen(7, kTurn).g.source == KILN_SCREEN_NUMBER_NONE);  // it is not shown
        CHECK(screen(7, 0x103).g.source == KILN_SCREEN_NUMBER_SHOWN);
    }
    CHECK(graph_input_hide_api(kModA, 7, 0) == KILN_OK);
    frame({7});
    for (uint32_t i = 0; i < kPlaces; ++i) CHECK(g.ents[7].number(0x100 + i) == static_cast<float>(i));
}

// The program runs for everything drawn: what no mod asks about must not cost a walk through the game's iterator.
void test_only_followed_creatures_cost() {
    fresh();
    std::vector<KilnEntity> base;
    for (KilnEntity e = 100; e < 1100; ++e) base.push_back(e);
    for (KilnEntity e : base) g.ents[e].fill();
    g.ents[7].fill();
    CHECK(screen(7).g.waiting == 1);
    for (int i = 0; i < 3; ++i) frame(base);
    CHECK(screen(7).g.waiting == 1);  // the screen has it, its graph has not run
    CHECK(g.iterations == 0);
    CHECK(kcr::g_screen.size() == 1);
    std::vector<KilnEntity> with = base;
    with.insert(with.begin() + 10, 7);
    frame(with);
    CHECK(screen(7).rc == KILN_OK && screen(7).g.waiting == 0);
    CHECK(g.iterations == 1 && g.rows == 11);  // not past the last followed one
    CHECK(show(kModA, 105, kTurn, 1) == KILN_OK);
    CHECK(show(kModA, 1099, kTurn, 2) == KILN_OK);
    frame(with);
    CHECK(g.ents[105].number(kTurn) == 1 && g.ents[1099].number(kTurn) == 2 && g.ents[106].numbers().empty());
}

void test_a_creature_that_cannot_be_reached() {
    fresh();
    for (KilnEntity e : {7u, 8u}) g.ents[e].fill();
    g.no_slot = {8};
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    CHECK(show(kModA, 8, kTurn, 1) == KILN_OK);
    for (int i = 0; i < 3; ++i) frame({7, 8});
    CHECK(g.ents[7].number(kTurn) == 1);  // one odd creature does not end it for the others
    CHECK(screen(8).g.waiting == 1);
    fresh();
    g.ents[8].fill();
    g.no_slot = {8};
    CHECK(show(kModA, 8, kTurn, 1) == KILN_OK);
    for (int i = 0; i < 3; ++i) frame({8});
    CHECK(show(kModA, 8, kTurn, 1) == KILN_ERR_UNAVAILABLE);
}

// Where kiln.world cannot tell whether a creature is still there, the program tells: it no longer meets it.
void test_gone_without_an_answer() {
    fresh();
    g.open_rc = KILN_ERR_UNAVAILABLE;
    g.ents[7].fill();
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    for (int i = 0; i < 300; ++i) frame({7});
    CHECK(g.ents[7].number(kTurn) == 1);
    for (int i = 0; i < 300; ++i) frame({});
    CHECK(kcr::g_screen.empty());
}

void test_two_mods_and_release() {
    fresh();
    g.ents[7].server = {{kTurn, 0.1f}};
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    CHECK(show(kModB, 7, kTurn, 2) == KILN_OK);
    CHECK(show(kModA, 7, kTurn, 3) == KILN_OK);  // a new value keeps its turn
    frame({7});
    CHECK(g.ents[7].number(kTurn) == 2);
    anim_screen_release_owner(kModB);
    frame({7});
    CHECK(g.ents[7].number(kTurn) == 3);
    anim_screen_release_owner(kModA);
    frame({7});
    CHECK(g.ents[7].number(kTurn) == 0.1f);
}

void test_gone_with_its_creature_and_the_world() {
    fresh();
    g.ents[7].fill();
    g.ents[8].fill();
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    CHECK(show(kModA, 8, kTurn, 1) == KILN_OK);
    frame({7, 8});
    g.ents[7].generation = 2;  // the id names another creature now
    g.ents.erase(8);
    frame({7});
    CHECK(g.ents[7].number(kTurn) == -999);
    CHECK(graph_input_hide_api(kModA, 8, 0) == KILN_ERR_NOT_FOUND);
    CHECK(show(kModA, 8, kTurn, 1) == KILN_ERR_NOT_FOUND);  // this screen has no such creature
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);
    KilnWorldEvent stop{};
    stop.size = sizeof stop;
    stop.kind = KILN_WORLD_CLIENT;
    stop.event = KILN_WORLD_STOPPING;
    g.world_fn(&stop, nullptr);
    frame({7});
    CHECK(g.ents[7].number(kTurn) == -999);
}

void test_reads() {
    fresh();
    g.ents[7].server = {{kServer, 0.25f}};
    Got got = screen(7);  // the first call for a creature starts the following
    CHECK(got.rc == KILN_OK && got.g.waiting == 1 && got.g.state_id == 0 && got.g.seconds < 0);
    CHECK(!g.locked_in_game);
    CHECK(screen(9).rc == KILN_ERR_NOT_FOUND);  // also of one that is not there yet
    frame({7});
    frame({7});
    got = screen(7);
    CHECK(got.rc == KILN_OK && got.g.waiting == 0 && got.g.state_id == kIdle);
    CHECK(got.g.seconds < 0);  // it was there before a mod asked about it
    CHECK(got.g.source == KILN_SCREEN_NUMBER_NONE);
    CHECK(screen(7, kServer).g.source == KILN_SCREEN_NUMBER_GAME && screen(7, kServer).g.value == 0.25f);
    CHECK(screen(7, kOther).g.source == KILN_SCREEN_NUMBER_NONE);
    g.ents[7].state = kRear;
    frame({7});
    g.now += 500'000'000;
    got = screen(7);
    CHECK(got.g.state_id == kRear && std::fabs(got.g.seconds - 0.5f) < 1e-3f);
    g.ents[7].retrigger = 1;  // the same look again
    frame({7});
    CHECK(screen(7).g.seconds >= 0 && screen(7).g.seconds < 0.001f);
    for (int i = 0; i < 3; ++i) frame({7});
    CHECK(screen(9).rc == KILN_ERR_NOT_FOUND);
    g.ents[9].state = kRear;  // comes into view: its clip starts now
    frame({7, 9});
    g.now += 250'000'000;
    CHECK(std::fabs(screen(9).g.seconds - 0.25f) < 1e-3f);
    CHECK(show(kModA, 7, kServer, -3) == KILN_OK);
    CHECK(screen(7, kServer).g.source == KILN_SCREEN_NUMBER_GAME);  // the last step had the server's
    frame({7, 9});
    got = screen(7, kServer);
    CHECK(got.g.source == KILN_SCREEN_NUMBER_SHOWN && got.g.value == -3);
    // one nobody asks about is forgotten; one that is asked about stays, also over a while without its program
    for (int i = 0; i < 300; ++i) {
        frame({7, 9});
        CHECK(screen(7).rc == KILN_OK);
    }
    CHECK(!kcr::g_screen.contains(9) && kcr::g_screen.contains(7));
    frame({});
    CHECK(screen(7).rc == KILN_OK);
    CHECK(graph_input_hide_api(kModA, 7, 0) == KILN_OK);
    // the id names another creature now: not the old one's state and time
    g.ents[7].generation = 2;
    frame({});
    CHECK(screen(7).rc == KILN_OK && screen(7).g.waiting == 1);
}

void test_refusals() {
    fresh();
    g.ents[7].fill();
    CHECK(show(0, 7, kTurn, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(show(kModA, 0, kTurn, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(show(kModA, 7, 0, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(show(kModA, 7, kTurn, std::nanf("")) == KILN_ERR_INVALID_ARGUMENT);
    KilnCreatureScreenGraph small{};
    small.size = 4;
    CHECK(graph_screen_get_api(7, 0, &small) == KILN_ERR_INVALID_ARGUMENT);
    kiln::retire::mark(77);
    CHECK(show(77, 7, kTurn, 1) == KILN_ERR_REVOKED);
    g.refl_ok = false;
    CHECK(show(kModA, 7, kTurn, 1) == KILN_OK);  // not yet known to be impossible
    frame({7});
    KilnStr why{};
    CHECK(graph_input_show_api(kModA, 7, kTurn, 1, &why) == KILN_ERR_UNAVAILABLE);
    CHECK(sv(why).find("this game build") != std::string_view::npos);
    CHECK(screen(7).rc == KILN_ERR_UNAVAILABLE);
}

}  // namespace

int main() {
    test_only_a_client();
    test_show_over_the_servers_and_hide(true);
    test_show_over_the_servers_and_hide(false);
    test_hide_keeps_the_numbers_after_it();
    for (bool refills : {true, false}) {
        test_hide_when_the_server_has_the_same_value(refills);
        test_every_place_taken(refills);
    }
    test_only_followed_creatures_cost();
    test_a_creature_that_cannot_be_reached();
    test_gone_without_an_answer();
    test_two_mods_and_release();
    test_gone_with_its_creature_and_the_world();
    test_reads();
    test_refusals();
    std::printf("kiln.creatures anim_screen: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
