// SPDX-License-Identifier: MIT
// Host test of kiln-emf's v28 on_player (api_players.cpp, players_model.cpp) through the production event relay
// (api_events.cpp) with fake kiln.players, kiln.caps, kiln.types, kiln.world and kiln.client: no game, no Wine.
//   players_test              the roster as EMF's: nothing before the load, everyone 1 s after the first step that
//                             follows it (the host first), readiness, the 250 ms reads, a late callback's introduction,
//                             deaths with their killers (the step's hits first, 10 s, not themselves), left and back as
//                             another entity, a faulting callback, a new session (nobody leaves, an old load arms nothing)
//   players_test host         the host (the local player on a hosted world) joins at once whatever kiln.players'
//                             gameplay flag says for them; not known as the local player yet: waits as anyone, joins
//                             at the read that knows them; a dedicated server has no host
//   players_test unavailable  this build cannot tell when a player's game is ready (players.gameplay off): refused
//   players_test goes-off     the row turns unavailable after a callback was taken: no events, the mod is told why
//   players_test no-types     no reflected EntityDiedEvent / HitEvent fields: joined and left come, "died" does not
//   players_test no-mods      no EMF mod loaded and no callback: no relay is registered
#include <cstdarg>
#include <cstdio>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "emf_internal.h"
#include "services/kiln_types.h"

static int failures = 0, checks = 0;
#define CHECK(x)                                                \
    do {                                                        \
        ++checks;                                               \
        if (!(x)) {                                             \
            ++failures;                                         \
            std::printf("FAIL %d: %s\n", __LINE__, #x);         \
        }                                                       \
    } while (0)

namespace kemf {
const KilnApi* g_api;
KilnOwner g_owner = 1;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
Paths P;
thread_local Context t_ctx;
static Mod mod_a, mod_b;
static Mod* active_mod = &mod_a;
static Mod* fault_mod = nullptr;  // guarded() reports a fault for this mod's callbacks (without calling them)
Mod* caller_mod(const void*) { return active_mod; }
Mod* mod_of_address(const void*) { return active_mod; }
std::vector<std::string> kiln_lines;
void logf(int, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    kiln_lines.emplace_back(buf);
}
std::map<const Mod*, std::vector<std::string>> mod_lines;
void mod_logf(const Mod* m, int, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    mod_lines[m].emplace_back(buf);
    if (std::getenv("KEMF_TEST_VERBOSE")) std::printf("  log %s\n", buf);
}
int unsupported_calls = 0, refusals = 0;
std::set<std::string> unsupported_fns;
void unsupported(const Mod*, const char* fn, const char* why) {
    ++unsupported_calls;
    if (fn) unsupported_fns.insert(fn);
    if (std::getenv("KEMF_TEST_VERBOSE")) std::printf("  unsupported %s: %s\n", fn ? fn : "", why ? why : "");
}
void refuse(const Mod*, const char*, const char*, bool) { ++refusals; }
void note_call(const char*) {}
void account(Mod*, uint64_t) {}
uint64_t qpc_ns() { return 0; }
static uint64_t clock_ms = 0;
uint64_t now_ms() { return clock_ms; }
static uint32_t session = 1;
uint32_t server_session() { return session; }
bool guarded(Mod* m, const char*, ThunkFn f, void* p) {
    if (m && m == fault_mod) return false;
    f(p);
    return true;
}
bool seh_copy(void* d, const void* s, size_t n) {
    if (!s || !d) return false;
    std::memcpy(d, s, n);
    return true;
}
bool seh_read_u32(uintptr_t p, uint32_t* v) { return seh_copy(v, reinterpret_cast<void*>(p), 4); }
bool seh_read_u64(uintptr_t p, uint64_t* v) { return seh_copy(v, reinterpret_cast<void*>(p), 8); }
bool seh_read_u16(uintptr_t p, uint16_t* v) { return seh_copy(v, reinterpret_cast<void*>(p), 2); }
bool seh_call(ThunkFn f, void* p, unsigned long*, uintptr_t*) {
    f(p);
    return true;
}
void keep_adapter_mapped() {}
uint32_t fnv1a(std::string_view s) {
    uint32_t h = 2166136261u;
    for (auto c : s) h = (h ^ static_cast<uint8_t>(c)) * 16777619u;
    return h;
}
uint32_t type_size(uint32_t hash) {
    return hash == fnv1a("keen::ecs::HitEvent") ? 248 : hash == fnv1a("keen::ecs::EntityDiedEvent") ? 16 : 0;
}
std::string format(const char*, ...) { return {}; }
const void* component_of(EmfWorld*, uint32_t, uint32_t, uint64_t*) { return nullptr; }

// the rest of the table: player_name (kiln.chat's, then kiln.players')
static std::map<uint32_t, std::string> names;
const EmfApi* api_table() {
    static EmfApi t = [] {
        EmfApi x{};
        x.player_name = [](EmfWorld*, uint32_t id, char* buf, uint32_t size) {
            if (buf && size) buf[0] = 0;
            auto it = names.find(id);
            if (it == names.end() || !buf || !size) return false;
            std::snprintf(buf, size, "%s", it->second.c_str());
            return true;
        };
        return x;
    }();
    return &t;
}
}  // namespace kemf
using namespace kemf;

// ---- fakes ----
static uintptr_t worlds[3] = {0x1000, 0, 0x2000};
static EmfWorld* server() { return reinterpret_cast<EmfWorld*>(worlds[0]); }
static std::map<std::string, KilnProgramDesc> programs;

// kiln.players: the last scan's players in game
struct Listed {
    uint32_t entity;
    uint64_t account;
    uint32_t flags;
};
static std::vector<Listed> players_now;
static int list_calls = 0;
static KilnPlayersApi players_api{};
// kiln.client: a hosted world (session HOST) whose local player is entity 1, as its state() says it (the local player
// only in a game, hosted or joined)
static uint32_t client_side = KILN_SIDE_CLIENT, client_session = KILN_SESSION_HOST;
static uint32_t host_entity = 1;
static bool local_known = true;
static KilnClientApi client_api{};
// kiln.caps: the row players.gameplay
static uint32_t gameplay_state = KILN_CAP_PENDING;
static bool gameplay_row = true;
static KilnCapsApi caps{};
// kiln.types: the reflection (EntityDiedEvent : GameEvent; HitEvent : BaseHitEvent : GameEvent)
struct FakeField {
    const char* name;
    const struct FakeType* type;
    uint64_t offset;
};
struct FakeType {
    const char* name;
    uint32_t size;
    const FakeType* inner;
    std::vector<FakeField> fields;
};
static const FakeType entity_id{"keen::ecs::EntityId", 4, nullptr, {}};
static const FakeType game_event{"keen::ecs::GameEvent", 8, nullptr, {}};
static const FakeType died_event{"keen::ecs::EntityDiedEvent", 16, &game_event, {{"deadEntityId", &entity_id, 8}}};
static const FakeType base_hit{"keen::ecs::BaseHitEvent", 160, &game_event,
                               {{"programId", &entity_id, 88}, {"rootSourceId", &entity_id, 144}, {"targetId", &entity_id, 148}}};
static const FakeType hit_event{"keen::ecs::HitEvent", 248, &base_hit, {{"rootTargetId", &entity_id, 160}}};
static bool reflection = true;
static KilnTypesApi types{};
static const KilnType* as_type(const FakeType* t) { return reinterpret_cast<const KilnType*>(t); }
static const FakeType* of(const KilnType* t) { return reinterpret_cast<const FakeType*>(t); }

// One event queue as the game keeps it (combat/evq.*: first block index +0, blocks +8, count +16, next block +0 of a
// block, 256-byte blocks of records from +8), records packed as walk_queue reads them.
struct Queue {
    uint16_t first = 1;
    uint8_t pad[6]{};
    uintptr_t blocks = 0;
    uint32_t count = 0;
};
alignas(8) static uint8_t died_blocks[4][256], hit_blocks[8][256];
static Queue died_q, hit_q;
static uint64_t iter[2];
static void fill(Queue& q, uint8_t (*blocks)[256], const std::vector<std::vector<uint8_t>>& recs, uint32_t stride) {
    std::memset(blocks, 0, sizeof(uint8_t[256]) * 4);
    size_t b = 0, off = 0;
    for (const auto& r : recs) {
        if (off + stride > 256 - 8) {
            const uint16_t next = static_cast<uint16_t>(b + 2);
            std::memcpy(blocks[b], &next, 2);
            ++b;
            off = 0;
        }
        std::memcpy(blocks[b] + 8 + off, r.data(), stride);
        off += stride;
    }
    q.blocks = reinterpret_cast<uintptr_t>(blocks);
    q.count = static_cast<uint32_t>(recs.size());
}
static std::vector<uint8_t> died(uint32_t entity) {
    std::vector<uint8_t> r(16, 0xEE);
    std::memcpy(r.data() + 8, &entity, 4);
    return r;
}
static std::vector<uint8_t> hit(uint32_t target, uint32_t source) {
    std::vector<uint8_t> r(248, 0xEE);
    std::memcpy(r.data() + 144, &source, 4);
    std::memcpy(r.data() + 148, &target, 4);
    return r;
}
constexpr int32_t kDiedSlot = 0, kHitSlot = 1;
// One server step at `ms`: the relays copy this step's events, then the after-step parts run (events, then players).
static void step(uint64_t ms, const std::vector<uint32_t>& deaths = {}, const std::vector<std::pair<uint32_t, uint32_t>>& hits = {}) {
    clock_ms = ms;
    std::vector<std::vector<uint8_t>> d, h;
    for (uint32_t e : deaths) d.push_back(died(e));
    for (auto [t, s] : hits) h.push_back(hit(t, s));
    fill(died_q, died_blocks, d, 16);
    fill(hit_q, hit_blocks, h, 248);
    if (programs.count("emf_ev")) {  // one relay for both, each type in its own slot
        iter[kDiedSlot] = reinterpret_cast<uintptr_t>(&died_q);
        iter[kHitSlot] = reinterpret_cast<uintptr_t>(&hit_q);
        auto& p = programs.at("emf_ev");
        p.each(nullptr, iter, 0, p.user);
    }
    events_after_step(server(), EMF_WORLD_SERVER);
    players_after_step(server(), EMF_WORLD_SERVER);
}

struct Got {
    std::vector<EmfPlayerEvent> ev;
    std::vector<const Mod*> mods;
    std::vector<bool> world_cb;
};
static Got got_a, got_b;
static void cb_a(EmfWorld* w, const EmfPlayerEvent* e, void*) {
    got_a.ev.push_back(*e);
    got_a.mods.push_back(t_ctx.mod);
    got_a.world_cb.push_back(t_ctx.world_cb && t_ctx.world == w && w == server());
}
static void cb_b(EmfWorld*, const EmfPlayerEvent* e, void*) {
    got_b.ev.push_back(*e);
    got_b.mods.push_back(t_ctx.mod);
}
static bool is(const EmfPlayerEvent& e, uint32_t kind, uint32_t player, uint64_t account, uint32_t killer = 0) {
    return e.size == sizeof(EmfPlayerEvent) && e.kind == kind && e.player == player && e.account == account && e.killer == killer;
}
static int lines_with(const Mod* m, const char* text) {
    int n = 0;
    for (const auto& l : mod_lines[m]) n += l.find(text) != std::string::npos;
    return n;
}

static void setup(KilnApi& api, KilnWorldApi& world) {
    api.world = [](uint32_t k) { return worlds[k]; };
    api.constant = [](KilnStr n, int64_t* v) -> KilnResult {
        const std::string s(n.ptr, n.len);
        *v = s == "combat/evq.first" ? 0 : s == "combat/evq.blocks" ? 8 : s == "combat/evq.count" ? 16 : s == "combat/evq.next" ? 0
             : s == "combat/evq.block_shift" ? 8 : -1;
        return *v < 0 ? KILN_ERR_NOT_FOUND : KILN_OK;
    };
    api.symbol = [](KilnStr, uintptr_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.service = [](KilnStr n, uint32_t) -> const void* {
        const std::string s(n.ptr, n.len);
        return s == KILN_TYPES_SERVICE && reflection ? &types : nullptr;
    };
    g_api = &api;
    world.header.size = sizeof world;
    world.register_program = [](KilnOwner, const KilnProgramDesc* d, KilnHandle* h) -> KilnResult {
        programs[std::string(d->name.ptr, d->name.len)] = *d;
        *h = programs.size();
        return KILN_OK;
    };
    world.program_slot = [](KilnHandle, int32_t kind, KilnStr n) -> int32_t {
        const std::string s(n.ptr, n.len);
        if (kind != KILN_SLOT_EVENT_IN) return -1;
        return s == "EntityDiedEvent" ? kDiedSlot : s == "HitEvent" ? kHitSlot : -1;
    };
    world.unregister_program = [](KilnHandle) -> KilnResult { return KILN_OK; };
    S.world = &world;

    players_api.header.size = sizeof players_api;
    players_api.list = [](uint32_t flags, KilnPlayer* out, uint32_t cap, uint32_t* n) -> KilnResult {
        ++list_calls;
        if (flags != KILN_PLAYERS_LIST_IN_GAME) return KILN_ERR_INVALID_ARGUMENT;
        *n = static_cast<uint32_t>(players_now.size());
        for (uint32_t i = 0; i < *n && i < cap; ++i) {
            out[i] = KilnPlayer{};
            out[i].entity = players_now[i].entity;
            out[i].state = KILN_PLAYER_IN_GAME;
            out[i].flags = players_now[i].flags | KILN_PLAYER_FROM_RECORDS;
            out[i].account_id = players_now[i].account;
        }
        return *n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    };
    S.players = &players_api;
    client_api.header.size = sizeof client_api;
    client_api.state = [](KilnClientState* out) -> KilnResult {
        if (!out || out->size < sizeof(KilnClientState)) return KILN_ERR_INVALID_ARGUMENT;
        *out = KilnClientState{};
        out->size = sizeof *out;
        out->side = client_side;
        out->session = client_session;
        const bool in_game = client_session == KILN_SESSION_HOST || client_session == KILN_SESSION_REMOTE;
        out->local_player = in_game && local_known ? host_entity : 0;
        return KILN_OK;
    };
    S.client = &client_api;
    caps.header.size = sizeof caps;
    caps.find = [](KilnStr n, KilnCapRow* out) -> KilnResult {
        if (std::string(n.ptr, n.len) != "players.gameplay" || !gameplay_row) return KILN_ERR_NOT_FOUND;
        out->state = gameplay_state;
        out->reason = gameplay_state == KILN_CAP_AVAILABLE ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING;
        out->text = gameplay_state == KILN_CAP_UNAVAILABLE ? KilnStr{"no ready field", 14} : KilnStr{"", 0};
        return KILN_OK;
    };
    S.caps = &caps;
    types.header.size = sizeof types;
    types.type_by_name = [](KilnStr n) -> const KilnType* {
        const std::string s(n.ptr, n.len);
        for (const FakeType* t : {&died_event, &hit_event, &base_hit, &game_event, &entity_id})
            if (s == t->name) return as_type(t);
        return nullptr;
    };
    types.event_type_count = []() -> uint32_t { return 4; };  // the game's event list, its base types included
    types.event_type_at = [](uint32_t i) -> const KilnType* {
        const FakeType* events[] = {&base_hit, &died_event, &game_event, &hit_event};
        return i < 4 ? as_type(events[i]) : nullptr;
    };
    types.type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        if (!t || !out || out->size != sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const FakeType* f = of(t);
        out->qualified_name = KilnStr{f->name, std::strlen(f->name)};
        out->type_size = f->size;
        out->kind = KILN_TYPE_STRUCT;
        out->field_count = static_cast<uint32_t>(f->fields.size());
        out->inner = as_type(f->inner);
        return KILN_OK;
    };
    types.type_field = [](const KilnType* t, uint32_t i, KilnTypeField* out) -> KilnResult {
        const FakeType* f = of(t);
        if (i >= f->fields.size()) return KILN_ERR_NOT_FOUND;
        out->name = KilnStr{f->fields[i].name, std::strlen(f->fields[i].name)};
        out->type = as_type(f->fields[i].type);
        out->offset = f->fields[i].offset;
        return KILN_OK;
    };
    names = {{1, "Host"}, {2, "Ann"}, {4, "Ann"}};
}

// ---- the roster as EMF's ----
static void test_roster(EmfApi& t) {
    CHECK(!t.on_player(nullptr, nullptr) && refusals == 1);
    CHECK(t.on_player(&cb_a, nullptr));  // the row is pending at load: taken
    players_on_ready(true);
    events_on_ready();
    players_after_ready();
    CHECK(programs.size() == 1 && programs.count("emf_ev") == 1 && programs.at("emf_ev").events_in.count == 2);

    // the host (1), a player whose game still loads (2), one whose account is not known yet (3)
    players_now = {{2, 0x22, KILN_PLAYER_HAS_GAMEPLAY}, {1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}, {3, 0, 0}};
    step(500);
    CHECK(got_a.ev.empty() && list_calls == 0);  // nothing before a world's load
    players_world_loaded();
    step(1000);  // the first step after the load: everyone joins 1 s later
    CHECK(got_a.ev.empty() && list_calls == 0);
    step(1999);
    CHECK(got_a.ev.empty() && list_calls == 0);
    step(2000);  // the row is still pending: not read
    CHECK(got_a.ev.empty() && list_calls == 0);
    gameplay_state = KILN_CAP_AVAILABLE;
    step(2010);
    CHECK(list_calls == 1 && got_a.ev.size() == 1);
    if (got_a.ev.size() == 1) {
        const EmfPlayerEvent& e = got_a.ev[0];
        CHECK(is(e, EMF_PLAYER_JOINED, 1, 0x11) && e.host == 1 && std::string(e.name) == "Host");
        CHECK(got_a.mods[0] == &mod_a && got_a.world_cb[0]);
    }

    // 2's game is ready: read again only 250 ms after the last read
    players_now[0].flags |= KILN_PLAYER_IN_GAMEPLAY;
    step(2200);
    CHECK(list_calls == 1 && got_a.ev.size() == 1);
    step(2260);
    CHECK(list_calls == 2 && got_a.ev.size() == 2 && is(got_a.ev[1], EMF_PLAYER_JOINED, 2, 0x22) && got_a.ev[1].host == 0 &&
          std::string(got_a.ev[1].name) == "Ann");

    // a callback added later is told who is there (the host first), to it alone
    active_mod = &mod_b;
    CHECK(t.on_player(&cb_b, nullptr));
    active_mod = &mod_a;
    step(2300);
    CHECK(got_a.ev.size() == 2 && got_b.ev.size() == 2);
    if (got_b.ev.size() == 2)
        CHECK(is(got_b.ev[0], EMF_PLAYER_JOINED, 1, 0x11) && is(got_b.ev[1], EMF_PLAYER_JOINED, 2, 0x22) && got_b.mods[0] == &mod_b);

    // deaths: the step's hits count (the relay hands deaths first), a hit 10 s old does not, nor one of their own;
    // a death of someone who has not joined is no event
    step(2400, {2}, {{2, 50}});
    CHECK(got_a.ev.size() == 3 && is(got_a.ev.back(), EMF_PLAYER_DIED, 2, 0x22, 50) && got_b.ev.size() == 3);
    step(2500, {}, {{2, 51}});
    step(12500, {2});
    CHECK(got_a.ev.size() == 4 && is(got_a.ev.back(), EMF_PLAYER_DIED, 2, 0x22, 51));  // exactly 10 s: still counts
    step(12600, {}, {{2, 52}});
    step(22601, {2});
    CHECK(got_a.ev.size() == 5 && is(got_a.ev.back(), EMF_PLAYER_DIED, 2, 0x22, 0));  // older: no killer
    step(22700, {1}, {{1, 60}, {1, 1}});
    CHECK(got_a.ev.size() == 6 && is(got_a.ev.back(), EMF_PLAYER_DIED, 1, 0x11, 0) && got_a.ev.back().host == 1);
    step(22800, {3, 77}, {{3, 50}});
    CHECK(got_a.ev.size() == 6);

    // back as another entity: left (the name last seen), then joined
    players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}, {4, 0x22, KILN_PLAYER_HAS_GAMEPLAY | KILN_PLAYER_IN_GAMEPLAY}};
    step(23000);
    CHECK(got_a.ev.size() == 8);
    if (got_a.ev.size() == 8)
        CHECK(is(got_a.ev[6], EMF_PLAYER_LEFT, 2, 0x22) && std::string(got_a.ev[6].name) == "Ann" &&
              is(got_a.ev[7], EMF_PLAYER_JOINED, 4, 0x22));

    // a callback that faults is switched off; the others go on
    fault_mod = &mod_b;
    players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}};
    step(23300);
    fault_mod = nullptr;
    CHECK(got_a.ev.size() == 9 && is(got_a.ev.back(), EMF_PLAYER_LEFT, 4, 0x22));
    const size_t b_before = got_b.ev.size();
    players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}, {4, 0x22, KILN_PLAYER_HAS_GAMEPLAY}};  // not ready (no event yet)
    step(23600);
    players_now[1].flags |= KILN_PLAYER_IN_GAMEPLAY;
    step(23900);
    CHECK(got_a.ev.size() == 10 && got_b.ev.size() == b_before);

    // a new server session: nobody leaves, and a load noted in the old one arms nothing
    players_world_loaded();
    session = 2;
    step(24200);
    step(26000);
    CHECK(got_a.ev.size() == 10);
    players_world_loaded();
    step(26100);
    step(27099);
    CHECK(got_a.ev.size() == 10);
    step(27100);
    CHECK(got_a.ev.size() == 12 && is(got_a.ev[10], EMF_PLAYER_JOINED, 1, 0x11) && is(got_a.ev[11], EMF_PLAYER_JOINED, 4, 0x22));
    CHECK(unsupported_calls == 0);
}

// ---- the host: ready at once on a hosted world, whatever kiln.players' gameplay flag says for them ----
static void test_host(EmfApi& t) {
    CHECK(t.on_player(&cb_a, nullptr));
    players_on_ready(true);
    events_on_ready();
    players_after_ready();
    gameplay_state = KILN_CAP_AVAILABLE;

    // a hosted world: kiln.players reads the host (1) and another player (2) as not in gameplay yet
    players_now = {{2, 0x22, KILN_PLAYER_HAS_GAMEPLAY}, {1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}};
    players_world_loaded();
    uint64_t ms = 1000;
    step(ms);
    step(ms += 1000);
    CHECK(list_calls == 1 && got_a.ev.size() == 1);
    if (got_a.ev.size() == 1)
        CHECK(is(got_a.ev[0], EMF_PLAYER_JOINED, 1, 0x11) && got_a.ev[0].host == 1 && std::string(got_a.ev[0].name) == "Host");
    // the flag never turns on for the host: joined once, and no more; 2 waits for theirs
    for (int i = 0; i < 40; ++i) step(ms += 250);
    CHECK(list_calls == 41 && got_a.ev.size() == 1 && !(players_now[1].flags & KILN_PLAYER_IN_GAMEPLAY));
    players_now[0].flags |= KILN_PLAYER_IN_GAMEPLAY;
    step(ms += 250);
    CHECK(got_a.ev.size() == 2 && is(got_a.ev.back(), EMF_PLAYER_JOINED, 2, 0x22) && got_a.ev.back().host == 0);
    // the host's flag turning on later changes nothing
    players_now[1].flags |= KILN_PLAYER_IN_GAMEPLAY;
    step(ms += 250);
    CHECK(got_a.ev.size() == 2);

    // a hosted game whose local player kiln.client does not know yet: the host waits as anyone, then joins as the host
    session = 2;
    local_known = false;
    players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}};
    players_world_loaded();
    step(ms = 20000);
    step(ms += 1000);
    step(ms += 250);
    CHECK(got_a.ev.size() == 2);
    local_known = true;
    step(ms += 250);
    CHECK(got_a.ev.size() == 3 && is(got_a.ev.back(), EMF_PLAYER_JOINED, 1, 0x11) && got_a.ev.back().host == 1);

    // a dedicated server: no host; a player read as not in gameplay waits for their flag
    session = 3;
    client_side = KILN_SIDE_SERVER;
    client_session = KILN_SESSION_DEDICATED;
    players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}};
    players_world_loaded();
    step(ms = 40000);
    step(ms += 1000);
    for (int i = 0; i < 4; ++i) step(ms += 250);
    CHECK(got_a.ev.size() == 3);
    players_now[0].flags |= KILN_PLAYER_IN_GAMEPLAY;
    step(ms += 250);
    CHECK(got_a.ev.size() == 4 && is(got_a.ev.back(), EMF_PLAYER_JOINED, 1, 0x11) && got_a.ev.back().host == 0);
    CHECK(unsupported_calls == 0);
}

int main(int argc, char** argv) {
    const std::string mode = argc > 1 ? argv[1] : "";
    KilnApi api{};
    KilnWorldApi world{};
    setup(api, world);
    EmfApi t{};
    fill_players(&t);
    CHECK(t.on_player != nullptr);
    if (!t.on_player) {
        std::printf("players_test %s: %d checks, %d failures\n", mode.c_str(), checks, failures);
        return 1;
    }
    if (mode.empty()) {
        test_roster(t);
    } else if (mode == "host") {
        test_host(t);
    } else if (mode == "unavailable") {
        gameplay_state = KILN_CAP_UNAVAILABLE;
        CHECK(!t.on_player(&cb_a, nullptr) && unsupported_fns.count("on_player") == 1);
        gameplay_row = false;  // a Kiln core without the row: the same
        CHECK(!t.on_player(&cb_a, nullptr) && unsupported_calls == 2);
    } else if (mode == "goes-off") {
        CHECK(t.on_player(&cb_a, nullptr));
        players_on_ready(true);
        events_on_ready();
        players_after_ready();
        players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}};
        players_world_loaded();
        step(1000);
        gameplay_state = KILN_CAP_UNAVAILABLE;
        step(2000);
        CHECK(got_a.ev.empty() && list_calls == 0 && lines_with(&mod_a, "no player events will arrive (capability players.gameplay "
                                                                          "is not available: no ready field)") == 1);
        step(3000);
        CHECK(got_a.ev.empty() && lines_with(&mod_a, "no player events will arrive") == 1);
        CHECK(!t.on_player(&cb_b, nullptr) && unsupported_fns.count("on_player") == 1);
    } else if (mode == "no-types") {
        reflection = false;
        CHECK(t.on_player(&cb_a, nullptr));
        players_on_ready(true);
        events_on_ready();
        players_after_ready();
        CHECK(programs.empty() && lines_with(&mod_a, "no \"died\" events") == 1);
        active_mod = &mod_b;
        CHECK(t.on_player(&cb_b, nullptr) && lines_with(&mod_b, "no \"died\" events") == 1);
        active_mod = &mod_a;
        gameplay_state = KILN_CAP_AVAILABLE;
        players_now = {{1, 0x11, KILN_PLAYER_HAS_GAMEPLAY}};
        players_world_loaded();
        step(1000);
        step(2000);
        CHECK(got_a.ev.size() == 1 && is(got_a.ev[0], EMF_PLAYER_JOINED, 1, 0x11));
        players_now.clear();
        step(2300);
        CHECK(got_a.ev.size() == 2 && is(got_a.ev[1], EMF_PLAYER_LEFT, 1, 0x11) && lines_with(&mod_a, "no \"died\" events") == 1);
    } else if (mode == "no-mods") {
        players_on_ready(false);
        events_on_ready();
        players_after_ready();
        int said = 0;
        for (const auto& l : kiln_lines) said += l.find("on_player") != std::string::npos;
        CHECK(programs.empty() && said == 0);
    } else {
        std::printf("unknown mode %s\n", mode.c_str());
        return 2;
    }
    std::printf("players_test %s: %d checks, %d failures\n", mode.c_str(), checks, failures);
    return failures ? 1 : 0;
}
