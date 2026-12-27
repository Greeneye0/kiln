// SPDX-License-Identifier: MIT
// Shared progression's production glue over synthetic memory. No game, Wine, or physical detours.
#include <condition_variable>
#include <future>
#include <mutex>

// Pause exactly one synthetic game-memory read to exercise admission racing a world stop, without timing a copy.
namespace {
std::mutex read_mu;
std::condition_variable read_cv;
const void* watched_read = nullptr;
bool read_entered = false, read_release = false, stop_entered = false;
thread_local bool pause_read = false;
}
extern "C" void* __real_memcpy(void*, const void*, size_t);
extern "C" void* __wrap_memcpy(void* dst, const void* src, size_t n) {
    if (pause_read && src == watched_read) {
        pause_read = false;
        std::unique_lock lock(read_mu);
        read_entered = true;
        read_cv.notify_all();
        read_cv.wait(lock, [] { return read_release; });
    }
    return __real_memcpy(dst, src, n);
}
#include "../knowledge.cpp"
#include "quest_layout_fixture.h"
#include "../../../core/src/owners_internal.h"
#include "services/kiln_players.h"

using namespace kiln::knowledge;

static int passed = 0, failed = 0;
#define CHECK(c) do { if (c) ++passed; else { ++failed; std::printf("FAIL %d: %s\n", __LINE__, #c); } } while (0)

// Unrelated modules are absent. The production service table still names their entry points under ASan.
namespace kiln::survivors {
void survivors_main(const KilnApi*, KilnOwner) {}
void survivors_ready() {}
}
namespace kiln::knowledge {
void catalog_clear() {
    std::lock_guard lock(read_mu);
    stop_entered = true;
    read_cv.notify_all();
}
void catalog_build(uintptr_t, uintptr_t) {}
static bool cat_ready = false;  // the quest-reward refusal asks the journal (kf-quest-xp)
static CatNpc fake_cat_npc{};
bool catalog_ready() { return cat_ready; }
uint32_t catalog_count(uint32_t) { return fake_cat_npc.npc.npc_id ? 1u : 0u; }
const CatNpc* catalog_npc(uint32_t i) { return (fake_cat_npc.npc.npc_id && i == 0) ? &fake_cat_npc : nullptr; }
const CatQuest* catalog_quest(uint32_t) { return nullptr; }
const CatQuery* catalog_query_by_id(uint32_t) { return nullptr; }
const CatQuery* catalog_query_at(uint32_t) { return nullptr; }
bool catalog_resolve(const std::string&, KilnKnowledgeName*) { return false; }
// 0x77: a quest's own entry id (its rewarded mark); 0x7701: one of its steps' ids, which is no reward
std::string catalog_name_of(uint32_t id, uint32_t) {
    return id == 0x77 ? "quest:00000077" : id == 0x7701 ? "quest:00000077.step1.done" : std::string();
}
std::string catalog_entry_name(uint32_t, uint32_t) { return {}; }
bool catalog_resolve_line(const std::string&, uint32_t*) { return false; }
std::string knowledge_resource_origin(uintptr_t) { return {}; }
void native_pack_install() {}
void native_pack_ready() {}
bool native_pack_boot() { return false; }
std::string native_pack_manifest() { return {}; }
bool native_pack_resolve(const std::string&, uint32_t*) { return false; }
KilnResult flame_status(KilnFlameStatus*) { return KILN_ERR_UNAVAILABLE; }
KilnResult flame_set(KilnOwner, uint32_t, uint64_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult flame_result(uint64_t, KilnFlameResult*) { return KILN_ERR_UNAVAILABLE; }
void flame_ready() {}
// the joined client's journal (local_journal.cpp, 0.2.0-dev.33.17, kiln#329) is not under test here
KilnResult KILN_CALL local_watch(KilnOwner, const KilnKnowledgeQuery*, uint32_t, uint32_t, uint64_t*,
                                 KilnResult (*)(KilnOwner)) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL local_read(uint64_t, uint8_t*, uint32_t, KilnKnowledgeLocalInfo*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL local_unwatch(uint64_t) { return KILN_ERR_UNAVAILABLE; }
void local_journal_owner_gone(KilnOwner) {}
void local_journal_main() {}
// nor the client's per-NPC dialogue snapshot (local_npc_dialogue.cpp, 1.0, kiln#435)
KilnResult KILN_CALL local_npc_dialogue_summary(KilnNpcDialogueSummary*, KilnEntity*, uint32_t, uint32_t*) {
    return KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL local_npc_dialogue_read(KilnEntity, KilnNpcDialogueOption*, uint32_t, uint32_t*, uint32_t,
                                             KilnNpcDialogueInfo*) { return KILN_ERR_UNAVAILABLE; }
void local_npc_dialogue_main() {}
bool npc_unlock_pages_server(uint64_t[2], uint32_t*, uint16_t*, uint32_t*) { return false; }
void roster_main() {}
void roster_ready() {}
void roster_world_event(const KilnWorldEvent*) {}
KilnResult roster_world(uint32_t, uint32_t*, uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult roster_budget(uint32_t, uint32_t, KilnCapacityInfo*) { return KILN_ERR_UNAVAILABLE; }
KilnResult npc_unlock_at(uint32_t, uint32_t, uint32_t, KilnNpcUnlockReply*) { return KILN_ERR_UNAVAILABLE; }
void start_stop_main() {}
}

namespace {
struct XpList { uintptr_t data = 0; uint64_t count = 2, capacity = 8; };
struct Sink { XpList* list; };
static int applies = 0;
static bool revoke = false;
static KilnOwnerRetiringFn retiring = nullptr;
static void* retiring_user = nullptr;
static KilnHooksApi hooks{};
static KilnOwnersInternalApi owners{};
static KilnGateFunctionsApi gf_api{};
static KilnApi api{};
static KilnPlayersApi players{};              // who plays entity 1 (kiln.players; not there until a test says so)
static uint32_t player_handle = 0x40;
static uint64_t player_joined = 10;
static KilnPlayersGateInternalApi gate{};     // the Gate's playerState binder (kiln.internal.players.gate)
struct FakeGfFns {
    uint32_t (*context)(uint32_t) = nullptr;
    void (*apply_op)(void*, void*, const void*) = nullptr;
    const uint8_t* (*player_find)(const void*, uint32_t) = nullptr;
    const uint8_t* (*world_find)(const void*, uint32_t) = nullptr;
    uint64_t (*index)(const void*, const uint32_t*) = nullptr;
    uint64_t (*apply_player)(void*, void*, const void*, uint64_t) = nullptr;
} G{};
static bool gf_all_resolved = false;
struct FakeEntrySub {
    KilnHandle h = 0;
    uint32_t func_id = 0;
    uint32_t phase = 0;
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy_user = nullptr;
};
struct FakeTapSub {
    KilnHandle h = 0;
    uint32_t func_id = 0;
    uint32_t tap_index = 0;
    KilnGameTapFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy_user = nullptr;
};
static std::vector<FakeEntrySub> gf_subs;
static std::vector<FakeTapSub> gf_taps;
static KilnHandle gf_next_h = 1;

static KilnResult KILN_CALL fake_gf_info(uint32_t id, KilnGameFuncInfo* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->stable_id = id;
    bool ok = gf_all_resolved;
    if (!ok) {
        if (id == gf::players::knowledgePlayerContext::kStableId) ok = G.context != nullptr;
        else if (id == gf::quests::knowledgeApplyOp::kStableId) ok = G.apply_op != nullptr;
        else if (id == gf::quests::staticPlayerFind::kStableId) ok = G.player_find != nullptr;
        else if (id == gf::quests::staticWorldFind::kStableId) ok = G.world_find != nullptr;
        else if (id == gf::players::knowledgeIndex::kStableId) ok = G.index != nullptr;
        else if (id == gf::quests::knowledgeApplyPlayer::kStableId) ok = G.apply_player != nullptr;
        else if (id == gf::quests::questReward::kStableId) ok = true;
    }
    out->state = ok ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    if (ok) out->address = 0x1000;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_gf_tap_info(uint32_t id, uint32_t tap_index, KilnGameFuncTapInfo* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->func_id = id;
    out->tap_index = tap_index;
    out->state = gf_all_resolved ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    if (gf_all_resolved) out->address = 0x1000;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_gf_sub(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                        KilnHandle* out) {
    const KilnHandle h = gf_next_h++;
    gf_subs.push_back({h, desc->func_id, desc->phase, fn, user, desc->destroy_user});
    if (out) *out = h;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_gf_sub_tap(KilnOwner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn, void* user,
                                            KilnHandle* out) {
    const KilnHandle h = gf_next_h++;
    gf_taps.push_back({h, desc->func_id, desc->tap_index, fn, user, desc->destroy_user});
    if (out) *out = h;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_gf_unsub(KilnHandle h) {
    for (auto it = gf_subs.begin(); it != gf_subs.end(); ++it) {
        if (it->h == h) {
            if (it->destroy_user) it->destroy_user(it->user);
            gf_subs.erase(it);
            return KILN_OK;
        }
    }
    for (auto it = gf_taps.begin(); it != gf_taps.end(); ++it) {
        if (it->h == h) {
            if (it->destroy_user) it->destroy_user(it->user);
            gf_taps.erase(it);
            return KILN_OK;
        }
    }
    return KILN_ERR_NOT_FOUND;
}
static KilnResult KILN_CALL fake_gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    auto ptr = [&](int i) { return reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[i])); };
    auto u32 = [&](int i) { return static_cast<uint32_t>(f->gpr[i]); };
    try {
        if (id == gf::players::knowledgePlayerContext::kStableId && G.context) {
            f->rax = G.context(u32(0));
            return KILN_OK;
        }
        if (id == gf::quests::knowledgeApplyOp::kStableId && G.apply_op) {
            G.apply_op(ptr(0), ptr(1), ptr(2));
            return KILN_OK;
        }
        if (id == gf::quests::staticPlayerFind::kStableId && G.player_find) {
            f->rax = reinterpret_cast<uintptr_t>(G.player_find(ptr(0), u32(1)));
            return KILN_OK;
        }
        if (id == gf::quests::staticWorldFind::kStableId && G.world_find) {
            f->rax = reinterpret_cast<uintptr_t>(G.world_find(ptr(0), u32(1)));
            return KILN_OK;
        }
        if (id == gf::players::knowledgeIndex::kStableId && G.index) {
            f->rax = G.index(ptr(0), static_cast<const uint32_t*>(ptr(1)));
            return KILN_OK;
        }
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
    return KILN_ERR_UNAVAILABLE;
}
static void init_fake_gf() {
    gf_api = {};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.info = &fake_gf_info;
    gf_api.tap_info = &fake_gf_tap_info;
    gf_api.subscribe = &fake_gf_sub;
    gf_api.subscribe_tap = &fake_gf_sub_tap;
    gf_api.unsubscribe = &fake_gf_unsub;
    gf_api.call = &fake_gf_call;
    gf::bind(&gf_api);
}
static uint64_t hk_apply_player(void* reg, void* xp, const void* op, uint64_t player) {
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(reg);
    frame.gpr[1] = reinterpret_cast<uintptr_t>(xp);
    frame.gpr[2] = reinterpret_cast<uintptr_t>(op);
    frame.gpr[3] = player;
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.func_id = gf::quests::knowledgeApplyPlayer::kStableId;
    call.frame = &frame;
    gf::quests::knowledgeApplyPlayer::BeforeEvent bev(&call);
    on_apply_player_before(bev);
    bev.flush_();
    if (G.apply_player) frame.rax = G.apply_player(reg, xp, op, player);
    gf::quests::knowledgeApplyPlayer::AfterEvent aev(&call);
    on_apply_player_after(aev);
    return frame.rax;
}
// kiln.progression's side of a quest reward (kf-quest-xp): what it was told
struct Told { KilnEntity player = 0; uint32_t entry = 0, count = 0, amounts[8] = {}; uint8_t withheld = 0; int calls = 0; } told;
static KilnProgressionInternalApi progression{};
struct Block { uint64_t capacity = 0; uintptr_t values = 0; uint8_t valid = 1; };
struct Registry { Block* blocks; uint64_t count = 1; uint8_t single = 0; };

void xp_setup() {
    init_fake_gf();
    g_xp_ok = true;
    L.xp_list = offsetof(Sink, list);
    L.xplist_count = offsetof(XpList, count);
    L.xplist_cap = offsetof(XpList, capacity);
    G.context = [](uint32_t p) { return p; };
    G.apply_op = [](void*, void* s, const void*) { ++applies; ++static_cast<Sink*>(s)->list->count; };
}
void xp_bounds_and_refusal() {
    xp_setup();
    XpList list;
    Sink sink{&list};
    auto mark = xp_mark(&sink);
    CHECK(mark.ok);
    list.count = 4;
    bool dropped = false;
    CHECK(xp_since(mark, true, &dropped) == 2 && dropped && list.count == 2);
    // An invalid post-apply count must never be written back as though it were a known append range.
    mark = xp_mark(&sink);
    list.count = list.capacity + 1;
    dropped = false;
    xp_since(mark, true, &dropped);
    CHECK(!dropped && list.count == list.capacity + 1);
    // A requested no-XP grant refuses before calling the game if its pending list cannot be marked.
    sink.list = nullptr;
    applies = 0;
    G.apply_op = [](void*, void*, const void*) { ++applies; };
    const auto bad = grant_op(1, &sink, 1, 9, KILN_KNOW_BOOL, 1, true);
    CHECK(!bad.ok && applies == 0);
    // A readable pre-mark alone does not prove that the post-apply list could be read.
    xp_setup();
    sink.list = &list;
    list.count = 2;
    G.apply_op = [](void*, void* s, const void*) { static_cast<Sink*>(s)->list = nullptr; };
    const auto lost = grant_op(1, &sink, 1, 9, KILN_KNOW_BOOL, 1, true);
    CHECK(!lost.ok && !lost.xp_known);
}

Registry* setup(Block& block, Registry& reg) {
    init_fake_gf();
    gf_all_resolved = false;
    hooks.header = {sizeof hooks, 2};
    hooks.subscribe_owner_retiring = [](KilnOwner, KilnOwnerRetiringFn fn, void* user, KilnHandle* out) -> KilnResult {
        retiring = fn; retiring_user = user; *out = 2; return KILN_OK;
    };
    owners.header = {sizeof owners, 2};
    owners.grants = [](KilnOwner, uint32_t* out) -> KilnResult { *out = 0; return revoke ? KILN_ERR_REVOKED : KILN_OK; };
    api.size = sizeof api;
    api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_HOOKS_SERVICE) return &hooks;
        if (n == KILN_GATE_FUNCTIONS_SERVICE) return &gf_api;
        if (n == KILN_OWNERS_INTERNAL_SERVICE) return &owners;
        if (n == KILN_PROGRESSION_INTERNAL_SERVICE) return &progression;
        if (n == KILN_PLAYERS_SERVICE && players.get) return &players;
        if (n == KILN_PLAYERS_GATE_INTERNAL_SERVICE && gate.knowledge_done) return &gate;
        return nullptr;
    };
    api.log = [](KilnOwner, int32_t, KilnStr) {};
    api.on_tick_thread = [] { return true; };
    g_api = &api;
    reg.blocks = &block;
    L.single = offsetof(Registry, single);
    L.blocks = offsetof(Registry, blocks);
    L.block_valid = offsetof(Block, valid);
    L.block_cap = offsetof(Block, capacity);
    L.block_values = offsetof(Block, values);
    L.stride = sizeof(Block);
    L.data_player_map = 0;
    G.player_find = [](const void*, uint32_t) -> const uint8_t* { return nullptr; };
    g_player_find_ok = true;
    G.index = [](const void*, const uint32_t*) -> uint64_t { return 0; };
    // the per-player apply queues the player's XP entry for a gain (the guard's detour cuts it back out)
    G.apply_player = +[](void*, void* xp, const void*, uint64_t) -> uint64_t {
        if (xp) ++static_cast<Sink*>(xp)->list->count;
        return 0;
    };
    g_apply_player_ok = true;
    g_know_ok = g_changes_ok = g_xp_ok = g_world_ok = g_applying = true;
    g_reg_any = reinterpret_cast<uintptr_t>(&reg);
    g_res_any = reinterpret_cast<uintptr_t>(&reg);
    cat_ready = true;  // the journal is read once a player is in game
    return &reg;
}
void owner_cleanup() {
    Block block;
    Registry reg;
    setup(block, reg);
    uint32_t id = 19;
    CHECK(t_experience_guard(7, 1, &id, 1) == KILN_OK && g_guard_count == 1);
    CHECK(retiring != nullptr);
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest req{sizeof req, 1, &entry, 1, 0, 1, 0};
    uint64_t cu = 0;
    CHECK(t_catchup_start(7, &req, &cu) == KILN_OK);
    revoke = true;
    if (retiring) retiring(7, retiring_user);
    CHECK(g_guard_count == 0 && g_guard_players == 0);
    KilnKnowledgeCatchUpStatus status{};
    CHECK(t_catchup_status(cu, &status) == KILN_OK && status.state == KILN_KNOW_CATCHUP_CANCELLED);
    CHECK(t_experience_guard(7, 1, &id, 1) != KILN_OK);
    CHECK(t_catchup_start(7, &req, nullptr) != KILN_OK);
    // a release from a revoked or an unknown owner is accepted and touches only its own (owner, player) ids
    revoke = false;
    CHECK(t_experience_guard(8, 1, &id, 1) == KILN_OK && g_guard_count == 1);
    revoke = true;
    CHECK(t_experience_guard(7, 1, nullptr, 0) == KILN_OK && g_guard_count == 1);
    CHECK(t_experience_guard(99, 1, nullptr, 0) == KILN_OK && g_guard_count == 1 && guarded(1, id));
    revoke = false;
    world_reset();
}
// experience_guard_get (1.0, KnowledgeScope.WithheldExperience): an owner's ids for a player as the guard holds them, and
// none once the guard dropped them (a release, a leave, the world's stop, the owner's unload, a fault).
void guard_get_reads_the_guard() {
    Block block;
    Registry reg;
    setup(block, reg);
    CHECK(kTable.header.size == sizeof(KilnKnowledgeApi) && kTable.experience_guard_get == &t_experience_guard_get &&
          kTable.npc_workshop_label == &t_npc_workshop_label);
    // Size checks for both old (368 B, without npc_workshop_label) and new (376 B, with npc_workshop_label at +368) sides.
    constexpr size_t kOldSize368 = offsetof(KilnKnowledgeApi, experience_guard_get) + sizeof(void*);
    constexpr size_t kNewSize376 = offsetof(KilnKnowledgeApi, npc_workshop_label) + sizeof(void*);
    CHECK(kOldSize368 == 368 && kNewSize376 == 376 && kTable.header.size >= kOldSize368 && kTable.header.size >= kNewSize376);
    CHECK(kOldSize368 < kNewSize376);  // a caller expecting npc_workshop_label refuses an older 368-byte table
    uint32_t npc_label = 99;
    CHECK(t_npc_workshop_label(0, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    api.on_tick_thread = [] { return false; };
    CHECK(t_npc_workshop_label(0, &npc_label) == KILN_ERR_WRONG_THREAD && npc_label == 0);
    api.on_tick_thread = [] { return true; };
    cat_ready = false;
    CHECK(t_npc_workshop_label(0, &npc_label) == KILN_ERR_UNAVAILABLE && npc_label == 0);
    cat_ready = true;
    CHECK(t_npc_workshop_label(0, &npc_label) == KILN_ERR_NOT_FOUND && npc_label == 0);
    fake_cat_npc.npc.npc_id = 0x12345678u;
    fake_cat_npc.workshop_label = 0x55aa1122u;
    CHECK(t_npc_workshop_label(0, &npc_label) == KILN_OK && npc_label == 0x55aa1122u);
    CHECK(t_npc_workshop_label(1, &npc_label) == KILN_ERR_NOT_FOUND && npc_label == 0);
    fake_cat_npc = {};
    uint32_t out[4] = {}, n = 99;
    auto read = [&](KilnOwner owner, KilnEntity player) {
        out[0] = out[1] = out[2] = out[3] = 0;
        n = 99;
        return t_experience_guard_get(owner, player, out, 4, &n);
    };
    CHECK(read(7, 1) == KILN_OK && n == 0);  // nothing set
    const uint32_t ids[4] = {0x30, 0x10, 0x30, 0x20}, other = 0x40;
    CHECK(t_experience_guard(7, 1, ids, 4) == KILN_OK);
    CHECK(read(7, 1) == KILN_OK && n == 3 && out[0] == 0x10 && out[1] == 0x20 && out[2] == 0x30);  // sorted, each once
    CHECK(read(8, 1) == KILN_OK && n == 0);  // another owner's
    CHECK(read(7, 2) == KILN_OK && n == 0);  // another player's
    // too small: how many there are, and the first cap
    CHECK(t_experience_guard_get(7, 1, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 3);
    out[0] = out[1] = out[2] = 0;
    CHECK(t_experience_guard_get(7, 1, out, 2, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 3 && out[0] == 0x10 &&
          out[1] == 0x20 && out[2] == 0);
    // bad arguments
    CHECK(t_experience_guard_get(7, 0, out, 4, &n) == KILN_ERR_INVALID_ARGUMENT && n == 0);
    CHECK(t_experience_guard_get(7, 65, out, 4, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_experience_guard_get(7, 1, nullptr, 4, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_experience_guard_get(7, 1, out, 4, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    // a refusal changes nothing
    block.valid = 0;
    CHECK(t_experience_guard(7, 1, &other, 1) == KILN_ERR_UNAVAILABLE);
    block.valid = 1;
    CHECK(read(7, 1) == KILN_OK && n == 3);
    // a release
    CHECK(t_experience_guard(7, 1, nullptr, 0) == KILN_OK && read(7, 1) == KILN_OK && n == 0);
    // the player left (Post saw the block go): gone, also while another player's ids are held
    CHECK(t_experience_guard(7, 1, &other, 1) == KILN_OK && read(7, 1) == KILN_OK && n == 1 && out[0] == 0x40);
    guard_player_left(1);
    CHECK(read(7, 1) == KILN_OK && n == 0);
    // the world stopped
    CHECK(t_experience_guard(7, 1, &other, 1) == KILN_OK);
    guard_player_left(0);
    CHECK(read(7, 1) == KILN_OK && n == 0);
    // the owner unloaded: only its ids go
    CHECK(t_experience_guard(7, 1, &other, 1) == KILN_OK && t_experience_guard(8, 1, ids, 2) == KILN_OK);
    CHECK(retiring != nullptr);
    if (retiring) retiring(7, retiring_user);
    CHECK(read(7, 1) == KILN_OK && n == 0);
    CHECK(read(8, 1) == KILN_OK && n == 2 && out[0] == 0x10 && out[1] == 0x30);
    // a fault turned the guard off: every id went
    guard_off("guard_get_reads_the_guard");
    CHECK(read(8, 1) == KILN_OK && n == 0);
    world_reset();
}
void left_before_first_shadow() {
    Block block;
    Registry reg;
    setup(block, reg);
    const uint32_t id = 21;
    CHECK(t_experience_guard(8, 1, &id, 1) == KILN_OK);
    g_w.reg = reinterpret_cast<uintptr_t>(&reg);
    g_applying = false;
    block.valid = 0;  // player left before Post established its first shadow
    KilnTickInfo tick{};
    tick.step = 1;
    on_post(&tick, nullptr);
    CHECK(g_guard_count == 0 && g_guard_players == 0);
    world_reset();
}
void admission_world_lifetime() {
    Block block;
    Registry reg;
    setup(block, reg);
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest req{sizeof req, 1, &entry, 1, 0, 1, 0};
    watched_read = &reg.single;
    read_entered = read_release = false;
    auto admission = std::async(std::launch::async, [&] {
        pause_read = true;
        return t_catchup_start(0, &req, nullptr);
    });
    {
        std::unique_lock lock(read_mu);
        CHECK(read_cv.wait_for(lock, std::chrono::seconds(2), [] { return read_entered; }));
    }
    auto stopping = std::async(std::launch::async, [] { world_reset(); });
    // The world stop must not return (allowing the game to free the registry) while admission still reads it.
    CHECK(stopping.wait_for(std::chrono::milliseconds(100)) == std::future_status::timeout);
    {
        std::lock_guard lock(read_mu);
        read_release = true;
    }
    read_cv.notify_all();
    admission.get();
    stopping.get();
    watched_read = nullptr;
    world_reset();
}
// Stop after the last admission read began but before it can enqueue, for both world and player requests.
void submit_world_lifetime() {
    static const uint8_t type = KILN_KNOW_BOOL;
    for (const KilnEntity target : {0u, 1u}) {
        Block block;
        Registry reg;
        setup(block, reg);
        L.static_type = 0;
        G.world_find = G.player_find = [](const void*, uint32_t) { return &type; };
        g_world_find_ok = g_player_find_ok = true;
        const KilnKnowledgeRequest req{sizeof req, KILN_KNOW_OP_GRANT, target, 19, 1, 0, nullptr, nullptr};
        watched_read = target ? static_cast<const void*>(&block.valid) : &type;
        read_entered = read_release = stop_entered = false;
        uint64_t id = 0;
        auto submission = std::async(std::launch::async, [&] {
            pause_read = true;
            return t_submit(0, &req, &id);
        });
        {
            std::unique_lock lock(read_mu);
            CHECK(read_cv.wait_for(lock, std::chrono::seconds(2), [] { return read_entered; }));
        }
        // The queue/drain mutex must already protect this memory read, not just the later push_back.
        const bool stop_can_pass = g_mu.try_lock();
        CHECK(!stop_can_pass);
        if (stop_can_pass) g_mu.unlock();
        auto stopping = std::async(std::launch::async, [] { world_reset(); });
        {
            std::unique_lock lock(read_mu);
            CHECK(read_cv.wait_for(lock, std::chrono::seconds(2), [] { return stop_entered; }));
        }
        // On the old code stop can finish here: force the stale enqueue to occur after its drain, without sleeps.
        if (stop_can_pass) stopping.get();
        {
            std::lock_guard lock(read_mu);
            read_release = true;
        }
        read_cv.notify_all();
        CHECK(submission.get() == KILN_OK && id != 0);
        if (stopping.valid()) stopping.get();
        watched_read = nullptr;
        {
            std::lock_guard lock(g_mu);
            CHECK(g_pending.empty());
            const auto done = std::find_if(g_done.begin(), g_done.end(), [&](const Done& d) { return d.res.request == id; });
            CHECK(done != g_done.end() && done->res.status == KILN_ERR_UNAVAILABLE &&
                  std::strstr(done->res.reason, "the world stopped"));
        }
        const auto submitted = c_submitted.load();
        uint64_t late_id = 0;
        CHECK(t_submit(0, &req, &late_id) == KILN_ERR_UNAVAILABLE && late_id == 0 && c_submitted == submitted);
        world_reset();
    }
    G.world_find = nullptr;
    g_world_find_ok = false;
}
void single_block_record() {
    Block block;
    Registry reg;
    setup(block, reg);
    reg.single = 1;
    g_rec_seen[0] = true;
    g_rec_seen[63] = false;
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest req{sizeof req, 64, &entry, 1, 0, 1, 0};
    uint64_t cu = 0;
    CHECK(t_catchup_start(0, &req, &cu) == KILN_OK);
    run_catch_ups(reinterpret_cast<uintptr_t>(&reg), nullptr, 0, 0);
    KilnKnowledgeCatchUpStatus status{};
    CHECK(t_catchup_status(cu, &status) == KILN_OK && status.state == KILN_KNOW_CATCHUP_DONE);
    world_reset();
}
}
// quests.quest_rewards (kf-quest-xp): a stand-in for trigger_quest_rewards' helper. It resolves two amounts into its
// list (12-byte {source, ..., amount at +8} entries, as the sigdb captures say), "pushes the mark", runs the paid-site
// mid hook with rax = the length and rsi = the list, then pays what the length says.
struct RewardEntry { uint8_t source; uint8_t pad[7]; uint32_t amount; };
static uint32_t paid = 0, list_length = 2;
static bool push_ok = true;
void* fake_reward(void* out, void*, const uint32_t*, void*, uint32_t) {
    RewardEntry list[2] = {{3, {}, 500}, {3, {}, 250}};
    paid = 0;
    if (!push_ok) return out;
    KilnRegisters regs{};
    regs.rax = list_length;
    regs.rsi = reinterpret_cast<uintptr_t>(list);
    auto ev = gf::quests::questReward::tap_rewardPaid::ModifyEvent::from_regs_(&regs, 0);
    on_quest_reward_paid(ev);
    ev.flush_(&regs);
    for (uint64_t i = 0; i < regs.rax && i < 2; ++i) paid += list[i].amount;
    return out;
}
void* hk_quest_reward(void* out, void* a1, const uint32_t* player, void* a3, uint32_t quest) {
    uint64_t stack_args[1] = {quest};
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(out);
    frame.gpr[1] = reinterpret_cast<uintptr_t>(a1);
    frame.gpr[2] = reinterpret_cast<uintptr_t>(player);
    frame.gpr[3] = reinterpret_cast<uintptr_t>(a3);
    frame.stack = stack_args;
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.func_id = gf::quests::questReward::kStableId;
    call.frame = &frame;
    gf::quests::questReward::BeforeEvent bev(&call);
    on_quest_reward_before(bev);
    bev.flush_();
    void* r = fake_reward(out, a1, player, a3, quest);
    frame.rax = reinterpret_cast<uintptr_t>(r);
    gf::quests::questReward::AfterEvent aev(&call);
    on_quest_reward_after(aev);
    return r;
}
void quest_setup() {
    progression.header = {sizeof progression, KILN_PROGRESSION_INTERNAL_VERSION};
    progression.quest_reward = [](KilnEntity p, uint32_t e, const uint32_t* a, const uint8_t*, uint32_t n, uint8_t w) {
        told.player = p, told.entry = e, told.count = n, told.withheld = w, ++told.calls;
        for (uint32_t i = 0; i < n && i < 8; ++i) told.amounts[i] = a[i];
    };
    L.quest_amount = offsetof(RewardEntry, amount);
    L.quest_stride = sizeof(RewardEntry);
    g_quest_state = 1;
}
void quest_rewards_guarded() {
    Block block;
    Registry reg;
    setup(block, reg);
    quest_setup();
    uint8_t out[8] = {};
    const uint32_t player = 1, quest = 0x77;
    // not guarded: the game pays, kiln.progression gets the entry id for the announcements
    hk_quest_reward(out, nullptr, &player, nullptr, quest);
    CHECK(paid == 750 && told.calls == 1 && told.withheld == 0 && told.entry == quest && told.player == 1 &&
          told.count == 2 && told.amounts[0] == 500 && told.amounts[1] == 250);
    // guarded for this player: the mark is pushed, nothing is paid, the amounts are told as withheld
    CHECK(t_experience_guard(7, 1, &quest, 1) == KILN_OK);
    hk_quest_reward(out, nullptr, &player, nullptr, quest);
    CHECK(paid == 0 && told.calls == 2 && told.withheld == 1 && told.count == 2 && told.amounts[0] == 500);
    CHECK(g_quest_withheld == 750);
    KilnKnowledgeShareStatus st{};
    st.size = sizeof st;
    CHECK(t_share_status(&st) == KILN_OK && st.quest_guard == 1 && st.quest_experience_withheld == 750);
    // another player, another quest: paid
    const uint32_t other = 2;
    hk_quest_reward(out, nullptr, &other, nullptr, quest);
    CHECK(paid == 750 && told.withheld == 0);
    hk_quest_reward(out, nullptr, &player, nullptr, 0x78);
    CHECK(paid == 750 && told.withheld == 0 && told.entry == 0x78);
    // the push failed: the game pays nothing and nobody is told
    push_ok = false;
    hk_quest_reward(out, nullptr, &player, nullptr, quest);
    CHECK(paid == 0 && told.calls == 4);
    push_ok = true;
    // a list longer than Kiln's bound: never guessed, the game pays, the quest part turns off with a reason
    list_length = 9;
    hk_quest_reward(out, nullptr, &player, nullptr, quest);
    CHECK(g_quest_state == -1 && told.calls == 4);
    list_length = 2;
    st = {};
    st.size = sizeof st;
    CHECK(t_share_status(&st) == KILN_OK && st.quest_guard == 0 && std::strstr(st.reason, "quest rewards not guarded"));
    // the guard itself stays on: the ids stay held (their knowledge XP is still withheld), only quest rewards pay
    CHECK(st.guard == 1 && st.guarded_ids == 1 && guarded(1, quest));
    // off: the game pays as it would, and nothing is read or told any more (QuestEntryId stays 0 while the row is off)
    hk_quest_reward(out, nullptr, &player, nullptr, quest);
    CHECK(paid == 750 && told.calls == 4);
    // off: an id that is a quest's rewarded mark is refused, others are not (a quest step's id is no reward); unknown
    // while the journal is not read
    cat_ready = true;
    CHECK(t_experience_guard(7, 1, &quest, 1) == KILN_ERR_UNAVAILABLE);
    const uint32_t plain = 0x99, step = 0x7701;
    CHECK(t_experience_guard(7, 1, &plain, 1) == KILN_OK);
    CHECK(t_experience_guard(7, 1, &step, 1) == KILN_OK);
    CHECK(t_experience_guard(7, 1, nullptr, 0) == KILN_OK);
    cat_ready = false;
    CHECK(t_experience_guard(7, 1, &plain, 1) == KILN_ERR_UNAVAILABLE);
    g_quest_state = 0;
    world_reset();
}
// guard-fault-release (Kindred Flame review): once the guard is off, whatever turned it off, nothing is withheld any more
// (its ids go and every withholding path checks that it works), a release is always accepted and new ids are refused.
void guard_after_faults() {
    const uint32_t player = 1, quest = 0x77, id = 19, both[2] = {19, 0x77};
    uint8_t out[8] = {};
    XpList list;
    Sink sink{&list};
    KilnKnowledgeShareStatus st{};
    {
        // XP suppression faults (the pending XP list did not validate or could not be cut)
        Block block;
        Registry reg;
        setup(block, reg);
        xp_setup();
        quest_setup();
        CHECK(t_experience_guard(7, player, both, 2) == KILN_OK && g_guard_count == 2);
        hk_quest_reward(out, nullptr, &player, nullptr, quest);
        CHECK(paid == 0 && told.withheld == 1);  // working: withheld
        xp_fault();
        CHECK(g_guard_count == 0 && g_guard_players == 0);
        hk_quest_reward(out, nullptr, &player, nullptr, quest);
        CHECK(paid == 750 && told.withheld == 0);
        CHECK(t_experience_guard(7, player, nullptr, 0) == KILN_OK);  // the mod can always clear its guard
        CHECK(t_experience_guard(7, player, &id, 1) == KILN_ERR_UNAVAILABLE);
        st = {};
        st.size = sizeof st;
        CHECK(t_share_status(&st) == KILN_OK && !st.guard && !st.quest_guard && st.guarded_ids == 0);
        g_xp_faulted = false;
        world_reset();
    }
    {
        // the in-step apply faults (the game's apply threw under a grant): the guard goes off with it
        Block block;
        Registry reg;
        setup(block, reg);
        xp_setup();
        quest_setup();
        CHECK(t_experience_guard(7, player, both, 2) == KILN_OK);
        list.count = 2;
        const uint64_t withheld = g_xp_withheld;
        hk_apply_player(nullptr, &sink, &id, player);
        CHECK(list.count == 2 && g_xp_withheld == withheld + 1);  // working: the player's XP entry is cut
        G.apply_op = [](void*, void*, const void*) { throw 1; };   // a structured exception on Windows
        Req q;
        q.r.op = KILN_KNOW_OP_GRANT;
        q.r.target = player;
        q.r.id = 0x55;
        q.type = KILN_KNOW_BOOL;
        Done d;
        apply_request(reinterpret_cast<uintptr_t>(&reg), nullptr, q, d);
        CHECK(!g_changes_ok && d.res.status == KILN_ERR_INTERNAL);
        CHECK(g_guard_count == 0 && g_guard_players == 0);
        hk_apply_player(nullptr, &sink, &id, player);
        CHECK(list.count == 3 && g_xp_withheld == withheld + 1);  // paid
        hk_quest_reward(out, nullptr, &player, nullptr, quest);
        CHECK(paid == 750 && told.withheld == 0);
        CHECK(t_experience_guard(7, player, nullptr, 0) == KILN_OK);
        CHECK(t_experience_guard(7, player, &id, 1) == KILN_ERR_UNAVAILABLE);
        world_reset();
    }
    {
        // a part that is off with ids still held (the check alone, not the drop): nothing is withheld, the release clears
        Block block;
        Registry reg;
        setup(block, reg);
        xp_setup();
        quest_setup();
        CHECK(t_experience_guard(7, player, both, 2) == KILN_OK);
        g_changes_ok = false;
        list.count = 2;
        hk_apply_player(nullptr, &sink, &id, player);
        CHECK(list.count == 3);
        hk_quest_reward(out, nullptr, &player, nullptr, quest);
        CHECK(paid == 750 && told.withheld == 0);
        CHECK(t_experience_guard(7, player, nullptr, 0) == KILN_OK && g_guard_count == 0);
        // the per-player detour did not install: a release is accepted, ids are refused
        g_changes_ok = true;
        g_guard_hook_state = -1;
        CHECK(t_experience_guard(7, player, nullptr, 0) == KILN_OK);
        CHECK(t_experience_guard(7, player, &id, 1) == KILN_ERR_UNAVAILABLE);
        g_guard_hook_state = 1;
        world_reset();
    }
    g_quest_state = 0;
}
// kindred-api (0.2.0-dev.32.17): what the guard withholds is posted as KILN_KNOW_EVENT_XP_WITHHELD in the step's Post: a
// knowledge id with the XP entries cut and its player object's experience value id, a quest reward's amounts one by one;
// nothing for what is paid, and share_status says the events come.
static uint8_t t_xp_object[128] = {};  // the object at +32: the reads of the layout's type and flags stay inside
void withheld_events() {
    Block block;
    Registry reg;
    setup(block, reg);
    xp_setup();
    quest_setup();
    const kiln::qb::Layout& Q = kiln::qb::layout();
    const uint32_t xp_value = 0xabcd1234;
    std::memset(t_xp_object, 0, sizeof t_xp_object);
    std::memcpy(t_xp_object + 32 + Q.obj_xp, &xp_value, 4);
    G.player_find = [](const void*, uint32_t id) -> const uint8_t* { return id == 19 ? t_xp_object + 32 : nullptr; };
    g_player_find_ok = true;
    const uint32_t player = 1, quest = 0x77, id = 19, plain = 0x99, both[2] = {19, 0x77};
    uint8_t out[8] = {};
    XpList list;
    Sink sink{&list};
    KilnKnowledgeShareStatus st{};
    st.size = sizeof st;
    CHECK(t_share_status(&st) == KILN_OK && st.withheld_events == 1);
    CHECK(t_experience_guard(7, player, both, 2) == KILN_OK);
    KilnTickInfo tick{};
    tick.step = 40;
    on_post(&tick, nullptr);  // what the tests before withheld (a world stop keeps the step's notes: they are posted)
    const uint64_t before = t_last_seq();
    list.count = 2;
    hk_apply_player(nullptr, &sink, &id, player);     // guarded: its entry is cut
    hk_apply_player(nullptr, &sink, &plain, player);  // not guarded: paid, no event
    hk_quest_reward(out, nullptr, &player, nullptr, quest);  // a guarded quest's reward: two amounts withheld
    CHECK(paid == 0 && told.withheld == 1);
    CHECK(t_last_seq() == before);  // posted in the step's Post, not from the game's threads
    tick.step = 41;
    on_post(&tick, nullptr);
    KilnKnowledgeEvent ev[8] = {};
    uint32_t n = 0;
    CHECK(t_events(before, ev, 8, &n) == KILN_OK && n == 3);
    CHECK(ev[0].kind == KILN_KNOW_EVENT_XP_WITHHELD && ev[0].target == player && ev[0].id == id &&
          ev[0].flags == KILN_KNOW_WITHHELD_KNOWLEDGE && ev[0].request == 1 && ev[0].extra == xp_value &&
          ev[0].old_value == 0 && ev[0].new_value == 0 && ev[0].step == 41);
    CHECK(ev[1].kind == KILN_KNOW_EVENT_XP_WITHHELD && ev[1].target == player && ev[1].id == quest &&
          ev[1].flags == KILN_KNOW_WITHHELD_QUEST_REWARD && ev[1].old_value == 500 && ev[1].new_value == 3 &&
          ev[1].request == 1 && ev[1].extra == 0);
    CHECK(ev[2].id == quest && ev[2].old_value == 250 && ev[2].flags == KILN_KNOW_WITHHELD_QUEST_REWARD);
    // nothing new: no event; an id whose object does not read has experience value id 0
    on_post(&tick, nullptr);
    CHECK(t_last_seq() == before + 3);
    const uint32_t other[1] = {0x55};
    CHECK(t_experience_guard(7, player, other, 1) == KILN_OK);
    hk_apply_player(nullptr, &sink, &other[0], player);
    on_post(&tick, nullptr);
    CHECK(t_events(before + 3, ev, 8, &n) == KILN_OK && n == 1 && ev[0].id == 0x55 && ev[0].extra == 0 && ev[0].request == 1);
    // the guard off: what is paid is no event
    xp_fault();
    hk_apply_player(nullptr, &sink, &other[0], player);
    on_post(&tick, nullptr);
    CHECK(t_last_seq() == before + 4);
    g_xp_faulted = false;
    G.player_find = [](const void*, uint32_t) -> const uint8_t* { return nullptr; };
    g_quest_state = 0;
    world_reset();
}
// Review: one knowledge event per (player, id) in a step, even when both a guard and a no-XP grant apply.
void withheld_event_duplicates_and_overflow() {
    Block block;
    Registry reg;
    setup(block, reg);
    xp_setup();
    post_withheld();
    const uint32_t id = 19;
    CHECK(t_experience_guard(7, 1, &id, 1) == KILN_OK);
    XpList list;
    Sink sink{&list};
    G.apply_op = [](void* r, void* s, const void* op) { hk_apply_player(r, s, op, 1); };
    const uint64_t before = t_last_seq();
    CHECK(grant_op(1, &sink, 1, id, KILN_KNOW_COUNTER, 1, true).ok);
    CHECK(grant_op(1, &sink, 1, id, KILN_KNOW_COUNTER, 1, true).ok);
    CHECK(list.count == 2);  // actually cut, not paid and not cut twice by the outer no-XP grant
    post_withheld();
    KilnKnowledgeEvent ev[8] = {};
    uint32_t n = 0;
    CHECK(t_events(before, ev, 8, &n) == KILN_OK && n == 1 && ev[0].request == 2);
    // A later step is a new event; a grant that appends no XP is not a withholding.
    const uint64_t next = t_last_seq();
    CHECK(grant_op(1, &sink, 1, id, KILN_KNOW_COUNTER, 1, true).ok);
    G.apply_op = [](void*, void*, const void*) {};
    CHECK(grant_op(1, &sink, 1, id, KILN_KNOW_BOOL, 1, true).ok);
    post_withheld();
    CHECK(t_events(next, ev, 8, &n) == KILN_OK && n == 1 && ev[0].request == 1);

    // Overflow of both buffers must be visible: the per-step note limit and the shared event ring (other event kinds
    // can overwrite withheld events in the very same Post, before the managed pump has a chance to read them).
    static std::string warnings;
    warnings.clear();
    api.log = [](KilnOwner, int32_t, KilnStr text) { warnings.append(text.ptr, text.len); warnings += '\n'; };
    const uint64_t start = t_last_seq(), lost = g_withheld_lost;
    for (uint32_t i = 0; i < kWithheldMax + 1; ++i)
        note_withheld(Withheld{1, i + 100, KILN_KNOW_WITHHELD_KNOWLEDGE, 0, 0, 1});
    CHECK(g_withheld_lost == lost + 1);
    post_withheld();
    CHECK(warnings.find("1 withholdings were not posted") != std::string::npos);
    warnings.clear();
    { std::lock_guard lock(g_mu); emit(KilnKnowledgeEvent{}); }
    CHECK(t_events(start, ev, 8, &n) == KILN_OK && n == 8);
    CHECK(warnings.find("1 knowledge events were not retained") != std::string::npos);
    api.log = [](KilnOwner, int32_t, KilnStr) {};
    world_reset();
}
// kf-api-fixes: list_states gives each set id's type from the build's static objects (as info() reads it) and its "new"
// markers; an id the target's objects do not have, or whose objects did not read, is KILN_KNOW_NONE with the reason.
struct ListBlock { uint64_t capacity = 8; uintptr_t values = 0, bits = 0, keys = 0; uint8_t valid = 1; };
struct ListReg { ListBlock* blocks; uint64_t count = 1; uint8_t single = 0; ListBlock world; };
struct StaticObject { uint32_t id; uint8_t type; };
static const StaticObject kPlayerObjects[] = {{0x10, KILN_KNOW_BOOL}, {0x11, KILN_KNOW_COUNTER}, {0x12, KILN_KNOW_FLAGS}};
static const StaticObject kWorldObjects[] = {{0x20, KILN_KNOW_COUNTER}};
const uint8_t* find_in(const StaticObject* objects, size_t n, uint32_t id) {
    if (id == 0x14) throw 1;  // the static map faults (a structured exception on Windows)
    for (size_t i = 0; i < n; ++i)
        if (objects[i].id == id) return reinterpret_cast<const uint8_t*>(&objects[i]);
    return nullptr;
}
void list_states_types() {
    Block unused;
    Registry unused_reg;
    setup(unused, unused_reg);
    ListBlock player;
    ListReg reg{&player, 1, 0, {}};
    // the player's map: 0x10..0x14 set (0x11 with a "new" marker), 0x15 present with 0 (revoked: not listed)
    uint64_t bits = 0b111111, values[8] = {1, 7 | (0x2ull << 32), 0b101, 1, 1, 0};
    uint32_t keys[8] = {0x10, 0x11, 0x12, 0x13, 0x14, 0x15};
    player.values = reinterpret_cast<uintptr_t>(values);
    player.bits = reinterpret_cast<uintptr_t>(&bits);
    player.keys = reinterpret_cast<uintptr_t>(keys);
    uint64_t wbits = 0b1, wvalues[8] = {3};
    uint32_t wkeys[8] = {0x20};
    reg.world.values = reinterpret_cast<uintptr_t>(wvalues);
    reg.world.bits = reinterpret_cast<uintptr_t>(&wbits);
    reg.world.keys = reinterpret_cast<uintptr_t>(wkeys);
    L.single = offsetof(ListReg, single);
    L.blocks = offsetof(ListReg, blocks);
    L.world_map = offsetof(ListReg, world);
    L.block_valid = offsetof(ListBlock, valid);
    L.block_cap = offsetof(ListBlock, capacity);
    L.block_values = offsetof(ListBlock, values);
    L.block_bits = offsetof(ListBlock, bits);
    L.block_keys = offsetof(ListBlock, keys);
    L.stride = sizeof(ListBlock);
    L.static_type = offsetof(StaticObject, type);
    L.data_player_map = 0;
    G.player_find = [](const void*, uint32_t id) { return find_in(kPlayerObjects, 3, id); };
    G.world_find = [](const void*, uint32_t id) { return find_in(kWorldObjects, 1, id); };
    g_player_find_ok = g_world_find_ok = true;
    g_w.reg = reinterpret_cast<uintptr_t>(&reg);
    g_reg_any = reinterpret_cast<uintptr_t>(&reg);
    g_res_any = reinterpret_cast<uintptr_t>(&reg);
    CHECK(kTable.header.size >= offsetof(KilnKnowledgeApi, list_states) + sizeof(void*) && kTable.list_states == &t_list_states);
    KilnKnowledgeListState out[8] = {};
    uint32_t n = 0;
    CHECK(t_list_states(1, out, 8, &n) == KILN_OK && n == 5);
    CHECK(out[0].id == 0x10 && out[0].value == 1 && out[0].type == KILN_KNOW_BOOL && out[0].type_reason == KILN_KNOW_TYPE_READ);
    CHECK(out[1].id == 0x11 && out[1].value == 7 && out[1].type == KILN_KNOW_COUNTER && out[1].new_mask == 0x2);
    CHECK(out[2].id == 0x12 && out[2].value == 0b101 && out[2].type == KILN_KNOW_FLAGS && out[2].new_mask == 0);
    CHECK(out[3].id == 0x13 && out[3].type == KILN_KNOW_NONE && out[3].type_reason == KILN_KNOW_TYPE_NO_OBJECT);
    CHECK(out[4].id == 0x14 && out[4].type == KILN_KNOW_NONE && out[4].type_reason == KILN_KNOW_TYPE_UNREAD);
    // the same count as list(), and BUFFER_TOO_SMALL with the first cap written when more are set
    KilnKnowledgeEntry plain[8] = {};
    uint32_t m = 0;
    CHECK(t_list(1, plain, 8, &m) == KILN_OK && m == n && plain[1].id == 0x11 && plain[1].value == 7);
    KilnKnowledgeListState two[2] = {};
    CHECK(t_list_states(1, two, 2, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 5 && two[1].type == KILN_KNOW_COUNTER);
    CHECK(t_list_states(1, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 5);
    // the world's map reads the world's objects
    CHECK(t_list_states(0, out, 8, &n) == KILN_OK && n == 1 && out[0].id == 0x20 && out[0].value == 3 &&
          out[0].type == KILN_KNOW_COUNTER && out[0].type_reason == KILN_KNOW_TYPE_READ);
    // no static objects to read (the world's resource is not found yet): every type unread, the values still listed
    g_res_any = 0;
    CHECK(t_list_states(1, out, 8, &n) == KILN_OK && n == 5 && out[0].type == KILN_KNOW_NONE &&
          out[0].type_reason == KILN_KNOW_TYPE_UNREAD && out[0].value == 1);
    // a player who is not in game, the wrong thread, bad arguments
    player.valid = 0;
    CHECK(t_list_states(1, out, 8, &n) == KILN_ERR_UNAVAILABLE);
    player.valid = 1;
    CHECK(t_list_states(1, nullptr, 8, &n) == KILN_ERR_INVALID_ARGUMENT && t_list_states(1, out, 8, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    api.on_tick_thread = [] { return false; };
    CHECK(t_list_states(1, out, 8, &n) == KILN_ERR_WRONG_THREAD);
    api.on_tick_thread = [] { return true; };
    G.world_find = nullptr;
    g_world_find_ok = false;
    g_w.reg = 0;
    world_reset();
}
// kf-api-fixes: experience_guard_ex says which refusal an UNAVAILABLE is (the journal not read yet is "not ready", apart
// from the guard being off), and share_status.guard_ready says when ids are taken.
void guard_refusals() {
    Block block;
    Registry reg;
    setup(block, reg);
    const uint32_t id = 0x99, quest = 0x77;
    uint32_t why = 99;
    KilnKnowledgeShareStatus st{};
    auto status = [&] {
        st = {};
        st.size = sizeof st;
        return t_share_status(&st) == KILN_OK;
    };
    CHECK(kTable.header.size >= offsetof(KilnKnowledgeApi, experience_guard_ex) + sizeof(void*) &&
          kTable.experience_guard_ex == &t_experience_guard_ex);
    // quest rewards not guarded here and the journal not read: every id is "not ready", not "off"
    g_quest_state = 0;
    cat_ready = false;
    CHECK(status() && st.size == 232 && st.guard == 1 && st.quest_guard == 0 && st.guard_ready == 0);
    CHECK(t_experience_guard_ex(7, 1, &id, 1, &why) == KILN_ERR_UNAVAILABLE && why == KILN_KNOW_GUARD_NOT_READY &&
          g_guard_count == 0);
    CHECK(t_experience_guard(7, 1, &id, 1) == KILN_ERR_UNAVAILABLE);  // the same answer, without saying which
    // the journal read: ready; ids are held, a quest's own entry id is refused for good
    cat_ready = true;
    CHECK(status() && st.guard_ready == 1);
    CHECK(t_experience_guard_ex(7, 1, &id, 1, &why) == KILN_OK && why == KILN_KNOW_GUARD_OK && g_guard_count == 1);
    CHECK(t_experience_guard_ex(7, 1, &quest, 1, &why) == KILN_ERR_UNAVAILABLE && why == KILN_KNOW_GUARD_QUEST_REWARD);
    // the player is not in game
    block.valid = 0;
    CHECK(t_experience_guard_ex(7, 1, &id, 1, &why) == KILN_ERR_UNAVAILABLE && why == KILN_KNOW_GUARD_NOT_IN_GAME);
    block.valid = 1;
    // quest rewards guarded: ready without the journal
    g_quest_state = 1;
    cat_ready = false;
    CHECK(status() && st.quest_guard == 1 && st.guard_ready == 1);
    CHECK(t_experience_guard_ex(7, 1, &quest, 1, &why) == KILN_OK && why == KILN_KNOW_GUARD_OK);
    // the guard off: never ready, "off"; a release is still taken; out_refusal may be null
    g_xp_ok = false;
    CHECK(status() && st.guard == 0 && st.guard_ready == 0);
    CHECK(t_experience_guard_ex(7, 1, &id, 1, &why) == KILN_ERR_UNAVAILABLE && why == KILN_KNOW_GUARD_OFF);
    CHECK(t_experience_guard_ex(7, 1, nullptr, 0, &why) == KILN_OK && why == KILN_KNOW_GUARD_OK);
    CHECK(t_experience_guard_ex(7, 1, &id, 1, nullptr) == KILN_ERR_UNAVAILABLE);
    // other results say nothing about a refusal
    CHECK(t_experience_guard_ex(7, 0, &id, 1, &why) == KILN_ERR_INVALID_ARGUMENT && why == KILN_KNOW_GUARD_OK);
    // a status asked for at the size before 0.2.0-dev.32.14 gets 224 bytes, nothing after them
    KilnKnowledgeShareStatus old{};
    old.size = 224;
    old.guard_ready = 7;
    CHECK(t_share_status(&old) == KILN_OK && old.size == 224 && old.guard_ready == 7);
    g_xp_ok = true;
    g_quest_state = 0;
    cat_ready = true;
    world_reset();
}

// pr-s5-quests: sigdb quests/blob.count is no feature's input (a lost capture holds no feature); kiln.knowledge turns its
// object lists off alone without it, after quests.objects' own check (a feature sigdb holds keeps its reason)
std::unordered_map<std::string, int64_t> t_consts;
bool t_objects_feature = true;
void objects_need_blob_capture() {
    xp_setup();
    t_consts = {{"quests/reg.world_map", 0x100}, {"quests/block.cap", 0x08}, {"quests/block.values", 0x10},
                {"quests/block.bits", 0x18}, {"quests/block.keys", 0x20}, {"quests/block.count", 0x28},
                {"quests/block.stride", 0x80}, {"quests/list.entry", 16}, {"quests/static_map.keys", 0x30},
                {"quests/blob.count", 4}};
    for (const char* f : {"cap", "values", "bits", "keys", "count"})
        t_consts[std::string("quests/reg.world_") + f] = 0x100 + t_consts[std::string("quests/block.") + f];
    api.feature = [](KilnStr n) { return std::string_view(n.ptr, n.len) != "quests.objects" || t_objects_feature; };
    gf_all_resolved = true;
    api.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        const auto it = t_consts.find(std::string(n.ptr, n.len));
        if (it == t_consts.end()) {
            const std::string_view name(n.ptr, n.len);
            if (name.starts_with("quests/blob") || name.starts_with("combat/") || name.starts_with("quests/qreward")) return KILN_ERR_NOT_FOUND;
            *out = 0x40;  // any other constant of the chain
            return KILN_OK;
        }
        *out = it->second;
        return KILN_OK;
    };
    auto load = [] {
        { std::lock_guard lock(g_mu); g_reason.clear(); }
        return load_layout();
    };
    CHECK(load() && g_know_ok && g_objects_ok && g_blob_count == 4 && share_reason().find("object") == std::string::npos);
    t_consts.erase("quests/blob.count");  // the capture lost: knowledge stays on, only the object lists are off
    CHECK(load() && g_know_ok && g_changes_ok && !g_objects_ok && g_blob_count == 0);
    CHECK(share_reason().find("sigdb quests/blob.count") != std::string::npos);
    CHECK(t_object_count(KILN_KNOW_OBJECTS_WORLD) == 0);
    t_objects_feature = false;  // quests.objects off as well: its own reason
    CHECK(load() && g_know_ok && !g_objects_ok && share_reason().find("feature quests.objects is off") != std::string::npos);
    gf_all_resolved = false;
    api.feature = nullptr, api.constant = nullptr;
}
void nested_cancel_and_order() {
    Block block;
    Registry reg;
    setup(block, reg);
    xp_setup();
    quest_setup();
    // Verify after-before-before subscription order for the lazily installed knowledgeApplyPlayer pair.
    CHECK(gf_subs.size() >= 2);
    size_t ap_after = 0, ap_before = 0;
    for (size_t i = 0; i < gf_subs.size(); ++i) {
        if (gf_subs[i].func_id == gf::quests::knowledgeApplyPlayer::kStableId) {
            if (gf_subs[i].phase == KILN_GF_PHASE_AFTER) ap_after = i + 1;
            if (gf_subs[i].phase == KILN_GF_PHASE_BEFORE) ap_before = i + 1;
        }
    }
    CHECK(ap_after > 0 && ap_before > ap_after);

    const uint32_t player = 1, id = 19, other_id = 20, quest = 0x77, other_quest = 0x78;
    const uint32_t both[2] = {id, quest};
    CHECK(t_experience_guard(7, player, both, 2) == KILN_OK);

    // Higher-priority cancel on a nested knowledgeApplyPlayer: on_apply_player_before is skipped, on_apply_player_after
    // still runs with cancelled=true. The outer guarded frame must stay intact and still cut its appended XP.
    XpList list;
    list.count = 2;
    Sink sink{&list};
    G.apply_player = +[](void* r, void* xp, const void* op, uint64_t p) -> uint64_t {
        if (xp) ++static_cast<Sink*>(xp)->list->count;
        uint32_t nested_op = 20;
        KilnCallFrame nf{};
        nf.gpr[0] = reinterpret_cast<uintptr_t>(r);
        nf.gpr[1] = reinterpret_cast<uintptr_t>(xp);
        nf.gpr[2] = reinterpret_cast<uintptr_t>(&nested_op);
        nf.gpr[3] = p;
        KilnGameFuncCall nc{};
        nc.size = sizeof nc;
        nc.func_id = gf::quests::knowledgeApplyPlayer::kStableId;
        nc.frame = &nf;
        nc.flags = KILN_GF_CALL_CANCELLED;
        gf::quests::knowledgeApplyPlayer::AfterEvent aev(&nc);
        on_apply_player_after(aev);
        CHECK(t_apply_player.depth == 1);
        (void)op;
        return 0;
    };
    const uint64_t withheld_before = g_xp_withheld.load();
    hk_apply_player(nullptr, &sink, &id, player);
    CHECK(list.count == 2 && g_xp_withheld.load() == withheld_before + 1 && t_apply_player.depth == 0);
    (void)other_id;

    // Higher-priority cancel on a nested questReward must not deactivate the enclosing QuestCall.
    uint8_t outer_out[8] = {}, inner_out[8] = {};
    KilnCallFrame of{};
    of.gpr[0] = reinterpret_cast<uintptr_t>(outer_out);
    of.gpr[2] = reinterpret_cast<uintptr_t>(&player);
    uint64_t o_stack[1] = {quest};
    of.stack = o_stack;
    KilnGameFuncCall oc{};
    oc.size = sizeof oc;
    oc.func_id = gf::quests::questReward::kStableId;
    oc.frame = &of;
    gf::quests::questReward::BeforeEvent obev(&oc);
    on_quest_reward_before(obev);
    CHECK(t_quest.active);
    KilnCallFrame nf{};
    nf.gpr[0] = reinterpret_cast<uintptr_t>(inner_out);
    nf.gpr[2] = reinterpret_cast<uintptr_t>(&player);
    uint64_t n_stack[1] = {other_quest};
    nf.stack = n_stack;
    KilnGameFuncCall nc{};
    nc.size = sizeof nc;
    nc.func_id = gf::quests::questReward::kStableId;
    nc.frame = &nf;
    nc.flags = KILN_GF_CALL_CANCELLED;
    gf::quests::questReward::AfterEvent naev(&nc);
    on_quest_reward_after(naev);
    CHECK(t_quest.active);
    const int told_before = told.calls;
    (void)fake_reward(outer_out, nullptr, &player, nullptr, quest);
    gf::quests::questReward::AfterEvent oaev(&oc);
    on_quest_reward_after(oaev);
    CHECK(!t_quest.active && paid == 0 && told.calls == told_before + 1 && told.withheld == 1);
    g_quest_state = 0;
    world_reset();
}

void post_idle_active_transitions() {
    struct ChangeList {
        uintptr_t data = 0;
        uint64_t count = 0;
    };
    struct RichMap {
        uint64_t capacity = 64;
        uintptr_t bits = 0;
        uintptr_t keys = 0;
        uintptr_t values = 0;
    };
    struct RichBlock {
        RichMap map;
        ChangeList changes;
        uint16_t version = 1;
        uint8_t valid = 1;
    };
    struct RichRegistry {
        RichMap world_map;
        ChangeList world_changes;
        uint16_t world_version = 1;
        RichBlock* blocks = nullptr;
        uint64_t count = 1;
        uint8_t single = 0;
    };

    Block dummy_b;
    Registry dummy_r;
    setup(dummy_b, dummy_r);
    const auto saved_L = L;

    uint64_t w_bits[1] = {1ull}, b_bits[1] = {1ull};
    uint32_t w_keys[64] = {0x101u}, b_keys[64] = {0x201u};
    uint64_t w_vals[64] = {1u}, b_vals[64] = {1u};
    alignas(8) uint8_t w_change[16] = {};
    alignas(8) uint8_t b_change[16] = {};

    RichBlock rb{};
    rb.map = {64, reinterpret_cast<uintptr_t>(b_bits), reinterpret_cast<uintptr_t>(b_keys), reinterpret_cast<uintptr_t>(b_vals)};
    rb.changes = {reinterpret_cast<uintptr_t>(b_change), 0};
    RichRegistry rr{};
    rr.world_map = {64, reinterpret_cast<uintptr_t>(w_bits), reinterpret_cast<uintptr_t>(w_keys), reinterpret_cast<uintptr_t>(w_vals)};
    rr.world_changes = {reinterpret_cast<uintptr_t>(w_change), 0};
    rr.blocks = &rb;
    rr.count = 1;

    L.single = offsetof(RichRegistry, single);
    L.blocks = offsetof(RichRegistry, blocks);
    L.world_map = offsetof(RichRegistry, world_map);
    L.world_changes = offsetof(RichRegistry, world_changes);
    L.world_version = offsetof(RichRegistry, world_version);
    L.stride = sizeof(RichBlock);
    L.block_cap = offsetof(RichMap, capacity);
    L.block_bits = offsetof(RichMap, bits);
    L.block_keys = offsetof(RichMap, keys);
    L.block_values = offsetof(RichMap, values);
    L.block_changes = offsetof(RichBlock, changes);
    L.block_version = offsetof(RichBlock, version);
    L.block_valid = offsetof(RichBlock, valid);
    L.list_count = offsetof(ChangeList, count);
    L.list_entry = 16;

    g_w.reg = reinterpret_cast<uintptr_t>(&rr);
    g_reg_any = g_w.reg;
    // Drain any withheld/done items left pending by earlier world_reset() tests (withheld notes intentionally survive world stop).
    post_withheld();
    deliver_done();
    g_events_observed.store(false, std::memory_order_release);
    g_catalog_built.store(false, std::memory_order_release);
    g_rows_on.store(true, std::memory_order_relaxed);
    g_xp_rows_on.store(true, std::memory_order_relaxed);
    g_quest_rows_on.store(true, std::memory_order_relaxed);
    g_xp_faulted.store(false, std::memory_order_relaxed);
    g_quest_state.store(0, std::memory_order_relaxed);
    cat_ready = false;

    KilnTickInfo tick{};
    tick.size = sizeof tick;

    // 1. Catalog not yet ready: want_post is 1 only on step % 8 == 0, 0 on other steps.
    tick.step = 1;
    CHECK(want_post(&tick, nullptr) == 0u);
    tick.step = 8;
    CHECK(want_post(&tick, nullptr) == 1u);
    cat_ready = true;
    on_post(&tick, nullptr);
    CHECK(g_catalog_built.load(std::memory_order_acquire));
    CHECK(want_post(&tick, nullptr) == 0u);  // latched ready -> idle even on step % 8 == 0!

    // 2. While idle (!g_events_observed, no catch-ups, no guards), world_version changes do NOT trigger scan_changes.
    rr.world_version = 2;
    CHECK(!g_world_sh.valid);
    tick.step = 9;
    on_post(&tick, nullptr);
    CHECK(!g_world_sh.valid && want_post(&tick, nullptr) == 0u);

    // 3. Idle character-record tracking inside knowledgeApplyQueue: e[12]==2 sets g_rec_seen[0] without waking WaitWorldJobs,
    //    and a catch-up while !g_events_observed succeeds WITHOUT populating a stale g_block_sh[0] shadow.
    b_change[12] = 2;
    rb.changes.count = 1;
    rb.version = 2;
    const uint32_t gen_before = g_rec_gen[0].load();
    observe_records_idle(g_w.reg);
    CHECK(g_rec_seen[0].load() && g_rec_gen[0].load() == gen_before + 1);
    observe_records_idle(g_w.reg);  // same version -> no double-bump
    CHECK(g_rec_gen[0].load() == gen_before + 1);
    {
        CHECK(!g_block_sh[0].valid);
        const KilnKnowledgeEntry idle_cu_entry{19, 1};
        KilnKnowledgeCatchUpRequest idle_cu_req{sizeof idle_cu_req, 1, &idle_cu_entry, 1, 0, 1, 0};
        uint64_t idle_cu_id = 0;
        CHECK(t_catchup_start(8, &idle_cu_req, &idle_cu_id) == KILN_OK);
        on_post(&tick, nullptr);
        CHECK(!g_block_sh[0].valid && g_rec_seen[0].load());
        run_catch_ups(g_w.reg, nullptr, 0, 0);
        KilnKnowledgeCatchUpStatus idle_cu_st{};
        CHECK(t_catchup_status(idle_cu_id, &idle_cu_st) == KILN_OK && idle_cu_st.state == KILN_KNOW_CATCHUP_DONE);
        on_post(&tick, nullptr);
        CHECK(g_cu_live.load() == 0 && !g_block_sh[0].valid && want_post(&tick, nullptr) == 0u);
    }
    rb.valid = 0;
    observe_records_idle(g_w.reg);  // player left -> cleared
    CHECK(!g_rec_seen[0].load());
    rb.valid = 1;
    rb.changes.count = 0;

    // 3b. Guard-only mode (!g_events_observed, g_cu_live == 0, g_guard_count > 0): on_apply_queue_after MUST still
    //     observe character-record marks (e[12]==2) so later catch-ups for newly joined players do not hang.
    {
        const uint32_t gid_guard_only = 19;
        CHECK(t_experience_guard(8, 1, &gid_guard_only, 1) == KILN_OK);
        CHECK(!g_events_observed.load(std::memory_order_acquire) && g_cu_live.load() == 0 && g_guard_count.load() == 1);
        b_change[12] = 2;
        rb.changes.count = 1;
        rb.version = 3;
        KilnCallFrame aq_frame{};
        aq_frame.gpr[0] = g_w.reg;
        KilnGameFuncCall aq_call{};
        aq_call.size = sizeof aq_call;
        aq_call.func_id = gf::quests::knowledgeApplyQueue::kStableId;
        aq_call.frame = &aq_frame;
        gf::quests::knowledgeApplyQueue::BeforeEvent aq_before(&aq_call);
        on_apply_queue_before(aq_before);
        gf::quests::knowledgeApplyQueue::AfterEvent aq_after(&aq_call);
        on_apply_queue_after(aq_after);
        CHECK(g_rec_seen[0].load());
        CHECK(t_experience_guard(8, 1, nullptr, 0) == KILN_OK);
        rb.valid = 0;
        observe_records_idle(g_w.reg);
        CHECK(!g_rec_seen[0].load());
        rb.valid = 1;
        rb.changes.count = 0;
    }

    // 3c. Security settings (vetoClientKnowledge / checkDialogue) and dialogue listen wake want_post when enabled so
    //     job-pushed holds are announced and resolved on the same step, and return to idle when disabled.
    g_veto.store(true, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 1u);
    g_veto.store(false, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 0u);
    g_check.store(true, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 1u);
    g_check.store(false, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 0u);
    g_changes_ok.store(false, std::memory_order_relaxed);
    g_rows_on.store(false, std::memory_order_relaxed);
    g_listen.store(KILN_KNOW_LISTEN_DIALOGUE, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 1u);
    g_listen.store(0, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 0u);
    g_changes_ok.store(true, std::memory_order_relaxed);
    g_rows_on.store(true, std::memory_order_relaxed);

    // 4. Pending -> in-flight apply -> done -> drained transitions keep want_post == 1 continuously with no gap.
    {
        std::lock_guard lock(g_mu);
        Req rq{};
        rq.id = 777;
        rq.submitted = 9;
        g_pending.push_back(rq);
        g_pending_count.store(1, std::memory_order_release);
    }
    CHECK(want_post(&tick, nullptr) == 1u);
    // Simulate on_apply_queue_after popping g_pending while apply_request is in flight before g_done is pushed.
    g_apply_in_flight.fetch_add(1, std::memory_order_acq_rel);
    {
        std::lock_guard lock(g_mu);
        g_pending.clear();
        g_pending_count.store(0, std::memory_order_release);
    }
    CHECK(want_post(&tick, nullptr) == 1u);  // still active during apply_request!
    {
        std::lock_guard lock(g_mu);
        Done d{};
        d.res.size = sizeof d.res;
        d.res.request = 777;
        d.res.status = KILN_OK;
        g_done.push_back(d);
        g_done_count.store(1, std::memory_order_release);
    }
    g_apply_in_flight.fetch_sub(1, std::memory_order_release);
    CHECK(want_post(&tick, nullptr) == 1u);
    on_post(&tick, nullptr);
    CHECK(g_done_count.load() == 0 && want_post(&tick, nullptr) == 0u);

    // 5. Withheld XP note wakes Post and returns to idle once drained.
    Withheld wh{};
    wh.player = 1;
    wh.id = 0x77;
    wh.flags = KILN_KNOW_WITHHELD_QUEST_REWARD;
    wh.amount = 50;
    wh.source = 1;
    wh.entries = 1;
    note_withheld(wh);
    CHECK(want_post(&tick, nullptr) == 1u);
    on_post(&tick, nullptr);
    CHECK(g_withheld_pending.load() == 0 && want_post(&tick, nullptr) == 0u);

    // 6. Experience guard wakes Post while active and returns to idle once cleared.
    const uint32_t gid = 19;
    CHECK(t_experience_guard(8, 1, &gid, 1) == KILN_OK);
    CHECK(want_post(&tick, nullptr) == 1u);
    CHECK(t_experience_guard(8, 1, nullptr, 0) == KILN_OK);
    CHECK(want_post(&tick, nullptr) == 0u);

    // 7. Catch-up wakes Post while active and returns to idle once retired.
    const KilnKnowledgeEntry cu_entry{19, 1};
    KilnKnowledgeCatchUpRequest cu_req{sizeof cu_req, 1, &cu_entry, 1, 0, KILN_KNOW_CATCHUP_NOW, 0};
    uint64_t cu_id = 0;
    CHECK(t_catchup_start(8, &cu_req, &cu_id) == KILN_OK);
    CHECK(want_post(&tick, nullptr) == 1u);
    CHECK(t_catchup_cancel(cu_id) == KILN_OK);
    on_post(&tick, nullptr);  // retires cancelled catch-up and clears g_cu_live
    CHECK(g_cu_live.load() == 0 && want_post(&tick, nullptr) == 0u);

    // 8. Dialogue / held queues wake Post and return to idle once cleared.
    {
        std::lock_guard lock(g_mu);
        g_dlg.push_back(DlgRec{10, 1, 0x33, 0});
        g_dlg_count.store(1, std::memory_order_release);
    }
    CHECK(want_post(&tick, nullptr) == 1u);
    on_post(&tick, nullptr);
    CHECK(g_dlg_count.load() == 0 && want_post(&tick, nullptr) == 0u);

    // 9. Lazy observer attach after prior catch-up + idle player mutations:
    //    - Record arrival in idle sets g_rec_seen[0] and player unlocks 0x202 while idle (block_version advances).
    //    - Polling t_last_seq() activates event observation; first on_post establishes clean world & player baselines
    //      with ZERO spurious historical events and MUST preserve g_rec_seen[0] for subsequent catch-ups.
    //    - Subsequent world and player mutations (including revoking idle-unlocked 0x202) emit exact events.
    b_bits[0] = 3ull;
    b_keys[1] = 0x202u;
    b_vals[1] = 5u;
    b_change[12] = 2;
    rb.changes.count = 1;
    rb.version = 4;
    observe_records_idle(g_w.reg);
    CHECK(g_rec_seen[0].load());
    rb.changes.count = 0;
    rb.version = 5;
    CHECK(!g_block_sh[0].valid);

    const uint64_t seq_before_attach = t_last_seq();
    CHECK(g_events_observed.load(std::memory_order_acquire) && want_post(&tick, nullptr) == 1u);
    tick.step = 10;
    on_post(&tick, nullptr);  // establishes world + player baselines cleanly without wiping g_rec_seen[0]
    CHECK(g_world_sh.valid && g_block_sh[0].valid && g_rec_seen[0].load() && t_last_seq() == seq_before_attach);

    // Catch-up starting after shadow baseline establishment still wakes immediately (g_rec_seen[0] was preserved).
    {
        const KilnKnowledgeEntry post_base_entry{19, 1};
        KilnKnowledgeCatchUpRequest post_base_req{sizeof post_base_req, 1, &post_base_entry, 1, 0, 1, 0};
        uint64_t post_base_id = 0;
        CHECK(t_catchup_start(8, &post_base_req, &post_base_id) == KILN_OK);
        run_catch_ups(g_w.reg, nullptr, 0, 0);
        KilnKnowledgeCatchUpStatus post_base_st{};
        CHECK(t_catchup_status(post_base_id, &post_base_st) == KILN_OK &&
              post_base_st.state == KILN_KNOW_CATCHUP_DONE);
        on_post(&tick, nullptr);
        CHECK(g_cu_live.load() == 0);
    }

    // Now mutate world entry 0x101 (1 -> 2) and revoke player entry 0x202 (5 -> 0) with change list entries.
    w_vals[0] = 2u;
    const uint32_t ch_id = 0x101u, ch_val = 2u;
    std::memcpy(w_change, &ch_id, 4);
    std::memcpy(w_change + 4, &ch_val, 4);
    w_change[12] = 0;
    rr.world_changes.count = 1;
    rr.world_version = 3;

    b_vals[1] = 0u;
    const uint32_t pch_id = 0x202u, pch_val = 0u;
    std::memcpy(b_change, &pch_id, 4);
    std::memcpy(b_change + 4, &pch_val, 4);
    b_change[12] = 0;
    rb.changes.count = 1;
    rb.version = 6;

    tick.step = 11;
    on_post(&tick, nullptr);
    KilnKnowledgeEvent evs[4]{};
    uint32_t got = 0;
    CHECK(t_events(seq_before_attach, evs, 4, &got) == KILN_OK && got == 2 &&
          evs[0].kind == KILN_KNOW_EVENT_CHANGED && evs[0].target == 0 && evs[0].id == 0x101u &&
          evs[0].old_value == 1u && evs[0].new_value == 2u &&
          evs[1].kind == KILN_KNOW_EVENT_CHANGED && evs[1].target == 1 && evs[1].id == 0x202u &&
          evs[1].old_value == 5u && evs[1].new_value == 0u);

    // 10. Single-player registry with count == 0 and non-null blocks pointer must not read past nblocks (matches
    //     player_block() bounds) and must clear slot 0 record/shadow state.
    {
        CHECK(g_rec_seen[0].load() && g_block_sh[0].valid && rb.valid == 1);
        rr.single = 1;
        rr.count = 0;
        observe_records_idle(g_w.reg);
        CHECK(!g_rec_seen[0].load());
        g_rec_seen[0].store(true, std::memory_order_release);
        tick.step = 12;
        on_post(&tick, nullptr);
        CHECK(!g_block_sh[0].valid && !g_rec_seen[0].load());
        rr.single = 0;
        rr.count = 1;
    }

    L = saved_L;
    world_reset();
}

// ---- a change is its character's ----
// A player entity belongs to the player's slot: a leave and another character's join can fall between two steps.
struct OneEntry {  // a player's map of one Bool entry, 19
    struct Player { Block map; uint16_t version = 0; uint64_t changes[2] = {}; } block;
    Registry reg;
    uint64_t value = 0;
    OneEntry() {
        static const uint8_t object[8] = {KILN_KNOW_BOOL};
        setup(block.map, reg);
        L.static_type = 0, L.static_flags = 4;
        L.block_version = offsetof(Player, version), L.block_changes = offsetof(Player, changes), L.list_count = 8;
        G.player_find = [](const void*, uint32_t id) { return id == 19 ? object : nullptr; };
        block.map.capacity = 1, block.map.values = reinterpret_cast<uintptr_t>(&value);
        now = this;
        G.context = [](uint32_t p) { return 1u | p << 16; };
        G.apply_op = [](void* r, void* sink, const void* op) { ++applies, now->value = 1, hk_apply_player(r, sink, op, 1); };
        G.apply_player = [](void*, void*, const void*, uint64_t) -> uint64_t { return 0; };
        g_w.reg = reinterpret_cast<uintptr_t>(&reg);
        g_xp_ok = false;  // no pending XP list here
        applies = 0;
        players.header = {sizeof players, KILN_PLAYERS_VERSION};
        players.get = [](KilnEntity e, KilnPlayer* out) -> KilnResult {
            if (e != 1) return KILN_ERR_NOT_FOUND;
            out->entity = e, out->state = KILN_PLAYER_IN_GAME, out->handle = player_handle, out->joined_step = player_joined;
            return KILN_OK;
        };
    }
    static OneEntry* now;
    void apply() {  // the game's knowledge update of a step, and Post
        KilnCallFrame frame{};
        frame.gpr[0] = reinterpret_cast<uintptr_t>(&reg);
        KilnGameFuncCall call{};
        call.size = sizeof call, call.func_id = gf::quests::knowledgeApplyQueue::kStableId, call.frame = &frame;
        gf::quests::knowledgeApplyQueue::BeforeEvent before(&call);
        on_apply_queue_before(before);
        if (game_grants) game_grants(), game_grants = nullptr;
        gf::quests::knowledgeApplyQueue::AfterEvent after(&call);
        on_apply_queue_after(after);
        deliver_done();
        catch_up_post(reinterpret_cast<uintptr_t>(&reg), g_step.load());
    }
    void (*game_grants)() = nullptr;
    KilnKnowledgeResult change(uint32_t op, void (*between)() = nullptr) {
        KilnKnowledgeRequest rq{sizeof rq, op, 1, 19, 1, 0, nullptr, nullptr};
        uint64_t id = 0;
        KilnKnowledgeResult r{};
        r.size = sizeof r;
        CHECK(t_submit(7, &rq, &id) == KILN_OK);
        if (between) between();
        apply();
        CHECK(t_result(id, &r) == KILN_OK);
        return r;
    }
};
OneEntry* OneEntry::now = nullptr;
void a_change_is_its_characters() {
    const auto L0 = L;
    OneEntry w;
    const auto next = +[] { player_handle += 0x40, ++player_joined; };
    g_stamps.init(&api);
    auto r = w.change(KILN_KNOW_OP_GRANT, next);
    CHECK(applies == 0 && w.value == 0 && r.status == KILN_ERR_UNAVAILABLE && !r.changed && std::strstr(r.reason, "player 1 left before the change"));
    w.value = 1;
    r = w.change(KILN_KNOW_OP_REVOKE, next);  // what the next character has is not taken either
    CHECK(w.value == 1 && r.status == KILN_ERR_UNAVAILABLE && std::strstr(r.reason, "player 1 left before the change"));
    w.value = 0;
    r = w.change(KILN_KNOW_OP_GRANT);
    CHECK(applies == 1 && w.value == 1 && r.status == KILN_OK && r.changed);
    // a catch-up raises the character it was started for, not the next one on the entity
    w.value = 0;
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest req{sizeof req, 1, &entry, 1, KILN_KNOW_CATCHUP_NOW, 0, 0};
    uint64_t cu = 0, mine = 0;
    CHECK(t_catchup_start(0, &req, &cu) == KILN_OK);
    next();
    CHECK(t_catchup_start(0, &req, &mine) == KILN_OK);
    w.apply();
    KilnKnowledgeCatchUpStatus st{};
    CHECK(t_catchup_status(cu, &st) == KILN_OK && st.state == KILN_KNOW_CATCHUP_PLAYER_LEFT && st.applied == 0 && std::strstr(st.reason, "player 1 left"));
    st = {};
    CHECK(t_catchup_status(mine, &st) == KILN_OK && st.state == KILN_KNOW_CATCHUP_DONE && st.applied == 1 && applies == 2);
    world_reset();
    deliver_done();
    L = L0;
}

// ---- kiln.internal.knowledge: what the Gate's playerState binder hears ----
struct Heard { KilnOwner owner; KilnEntity target; uint32_t id, value, op, ok; };
std::vector<Heard> heard;  // a request's callback: op 100
void the_gate_hears_the_games_grants() {
    const auto L0 = L;
    OneEntry w;
    gate.header = {sizeof gate, KILN_PLAYERS_GATE_INTERNAL_VERSION};
    gate.knowledge_done = [](KilnOwner owner, KilnEntity target, uint32_t id, uint32_t value, uint32_t op, uint32_t ok, KilnStr) {
        heard.push_back({owner, target, id, value, op, ok});
    };
    const auto game = +[] {
        const uint32_t op[4] = {19, KILN_KNOW_BOOL, 1, 1u | 1u << 16}, none[4] = {20, KILN_KNOW_BOOL, 1, 1u | 1u << 16};
        hk_apply_player(&OneEntry::now->reg, nullptr, op, 1);
        hk_apply_player(&OneEntry::now->reg, nullptr, none, 1);  // no player entry
    };
    w.game_grants = game;
    w.apply();
    CHECK(heard.empty());  // nobody asked
    w.change(KILN_KNOW_OP_SET);
    CHECK(heard.empty());  // a set is no action of playerState
    CHECK(kInternal.tell_game_grants(1) == KILN_OK);
    w.value = 1;  // a mod's list gave it already: the game's grant changes nothing, and is the character's all the same
    w.game_grants = game;
    KilnKnowledgeRequest rq{sizeof rq, KILN_KNOW_OP_GRANT, 1, 19, 1, 0, +[](const KilnKnowledgeResult*, void*) { heard.push_back({0, 0, 0, 0, 100, 0}); }, nullptr};
    CHECK(t_submit(7, &rq, nullptr) == KILN_OK);
    rq.callback = nullptr, rq.op = KILN_KNOW_OP_SET;
    CHECK(t_submit(8, &rq, nullptr) == KILN_OK);
    w.apply();
    // the game's, then the mods' in their order, each with its callback; Kiln's own apply is not the game's grant
    CHECK(heard.size() == 4);
    if (heard.size() == 4) {
        CHECK(heard[0].owner == 0 && heard[0].target == 1 && heard[0].id == 19 && heard[0].value == 1 && heard[0].op == KILN_KNOW_OP_GRANT && heard[0].ok);
        CHECK(heard[1].owner == 7 && heard[1].op == KILN_KNOW_OP_GRANT && heard[2].op == 100 && heard[3].owner == 8 && heard[3].op == KILN_KNOW_OP_SET);
    }
    // a catch-up of what is there already gives nothing, and the character has it from there too; one that grants says both
    heard.clear();
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest req{sizeof req, 1, &entry, 1, KILN_KNOW_CATCHUP_NOW, 0, 0};
    CHECK(t_catchup_start(7, &req, nullptr) == KILN_OK);
    w.value = 1;
    w.apply();
    const auto at_least = [](const Heard& h) { return h.owner == 0 && h.target == 1 && h.op == KILN_PLAYERS_GATE_KNOW_AT_LEAST && h.id == 19 && h.value == 1 && h.ok; };
    CHECK(heard.size() == 1 && at_least(heard[0]));
    heard.clear();
    w.value = 0;
    CHECK(t_catchup_start(7, &req, nullptr) == KILN_OK);
    w.apply();
    CHECK(heard.size() == 2 && heard[0].owner == 7 && heard[0].op == KILN_KNOW_OP_GRANT && at_least(heard[1]));
    heard.clear();
    CHECK(kInternal.tell_game_grants(0) == KILN_OK);
    w.game_grants = game;
    w.apply();
    CHECK(heard.empty());
    // the character's record: its own only (the next character on the entity waits for its own)
    g_rec_seen[0] = false;
    CHECK(!kInternal.record_arrived(1));
    g_rec_session[0] = session_of(1), g_rec_seen[0] = true;
    CHECK(kInternal.record_arrived(1) && !kInternal.record_arrived(0) && !kInternal.record_arrived(65));
    ++player_joined;
    CHECK(!kInternal.record_arrived(1));
    g_rec_session[0] = 0;  // it came before kiln.players saw the player in game
    CHECK(kInternal.record_arrived(1));
    g_changes_ok = false;
    CHECK(kInternal.tell_game_grants(1) == KILN_ERR_UNAVAILABLE && !g_tell_game);
    gate.knowledge_done = nullptr;
    world_reset();
    deliver_done();
    L = L0;
}
// ---- end of the Gate's ----
// What the Gate's playerState hears is about the character who has the entity then
void what_the_gate_hears_is_its_characters() {
    const auto L0 = L;
    OneEntry w;
    const auto next = +[] { player_handle += 0x40, ++player_joined; };
    g_stamps.init(&api);
    g_events_observed = false;
    static int told = 0;
    gate.header = {sizeof gate, KILN_PLAYERS_GATE_INTERNAL_VERSION};
    gate.knowledge_done = +[](KilnOwner, KilnEntity, uint32_t, uint32_t, uint32_t, uint32_t, KilnStr) { ++told; };
    CHECK(w.change(KILN_KNOW_OP_GRANT, next).status == KILN_ERR_UNAVAILABLE && told == 0);  // not the next one's refusal
    CHECK(w.change(KILN_KNOW_OP_GRANT).status == KILN_OK && told == 1);
    const auto late = +[] {
        KilnTickInfo tick{};
        tick.step = (g_step.load() | 7) + 58;  // no apply took it in time
        on_post(&tick, nullptr);
    };
    CHECK(w.change(KILN_KNOW_OP_GRANT, late).status == KILN_ERR_UNAVAILABLE && told == 2);
    static void (*const s_late)() = late;
    CHECK(w.change(KILN_KNOW_OP_GRANT, +[] { player_handle += 0x40, ++player_joined, s_late(); }).status == KILN_ERR_UNAVAILABLE && told == 2);
    CHECK(w.change(KILN_KNOW_OP_GRANT, +[] { player_handle += 0x40, ++player_joined, world_reset(); }).status == KILN_ERR_UNAVAILABLE && told == 2);
    L = L0;
}
// A catch-up can start before kiln.players has the player in game (the game opens a joining player's knowledge seconds
// earlier): from then on it is that character's
void a_catch_up_gets_its_character_when_it_is_known() {
    const auto L0 = L;
    OneEntry w;
    g_stamps.init(&api);
    const auto in_game = players.get;
    players.get = [](KilnEntity, KilnPlayer*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest req{sizeof req, 1, &entry, 1, 0, 0, 0};  // waits for the character's record
    uint64_t cu = 0;
    CHECK(t_catchup_start(0, &req, &cu) == KILN_OK);
    KilnKnowledgeCatchUpStatus st{};
    w.apply();
    CHECK(t_catchup_status(cu, &st) == KILN_OK && st.state == KILN_KNOW_CATCHUP_WAITING);
    players.get = in_game;
    w.apply();
    CHECK(t_catchup_status(cu, &st) == KILN_OK && st.state == KILN_KNOW_CATCHUP_WAITING);
    player_handle += 0x40, ++player_joined;
    g_rec_seen[0] = true;  // the next character's record
    w.apply();
    CHECK(t_catchup_status(cu, &st) == KILN_OK && st.state == KILN_KNOW_CATCHUP_PLAYER_LEFT && std::strstr(st.reason, "player 1 left"));
    CHECK(applies == 0 && w.value == 0);
    world_reset();
    deliver_done();
    L = L0;
}

int main() {
    quest_fixture::use();  // the game's quest layouts, as every supported build has them (knowledge.cpp reads by them)
    xp_bounds_and_refusal();
    owner_cleanup();
    guard_get_reads_the_guard();
    single_block_record();
    g_lab_blocks = UINT64_MAX;
    world_reset();
    CHECK(g_lab_blocks == 0);  // no new world's player block belongs to the previous lab
    left_before_first_shadow();
    admission_world_lifetime();
    submit_world_lifetime();
    quest_rewards_guarded();
    guard_after_faults();
    list_states_types();
    guard_refusals();
    withheld_events();
    withheld_event_duplicates_and_overflow();
    objects_need_blob_capture();
    nested_cancel_and_order();
    post_idle_active_transitions();
    a_change_is_its_characters();
    the_gate_hears_the_games_grants();
    what_the_gate_hears_is_its_characters();
    a_catch_up_gets_its_character_when_it_is_known();
    while (!gf_subs.empty()) fake_gf_unsub(gf_subs.back().h);
    while (!gf_taps.empty()) fake_gf_unsub(gf_taps.back().h);
    std::printf("share_runtime_test: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
