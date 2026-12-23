// SPDX-License-Identifier: MIT
// Production refresh glue with host fakes. No Windows/game code is executed; C++ exceptions only model a stage fault.
// SEH itself, native function addresses, actual job scheduling and network/save delivery are not tested here.
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>
#include "../progression.cpp"
#include "../../skills/cost_ledger.h"
#include "../../../core/src/gate_functions_schema.g.h"

namespace {
uint32_t entity_1_handle = 0x40;   // whose connection plays entity 1
uint64_t entity_1_joined = 10;
bool entity_1_here = true;
int told = 0, nodes_told = 0;      // what the Gate's binder heard
}
namespace kiln::players {
bool in_game(KilnEntity e) { return e != 1 || entity_1_here; }
bool get(KilnEntity e, KilnPlayer* out) {
    if (!in_game(e)) return false;
    out->handle = e == 1 ? entity_1_handle : 0x80 + static_cast<uint32_t>(e);
    out->joined_step = e == 1 ? entity_1_joined : 1;
    return true;
}
}
namespace kiln::gate_players {
void progression_done(KilnOwner, const KilnProgressionRequest&, const KilnProgressionResult&, uint64_t) { ++told; }
void respec_left(uint64_t, uint64_t) {}
void nodes_changed(KilnEntity) { ++nodes_told; }
}

namespace kiln::progression {
namespace {
int pass = 0, fail = 0;
#define CHECK(x) ((x) ? ++pass : (++fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))
std::vector<std::string> logs;
KilnApi api{};
KilnWorldApi world_api{};
KilnGateFunctionsApi gf_api{};
struct FakeGameFns {
    void* (*attr_find)(void*, uint32_t, void*) = nullptr;
    uint32_t (*level_cap)(void*) = nullptr;
    uint32_t (*per_level)(void*) = nullptr;
    uint32_t (*xp_for_level)(uint32_t, void*) = nullptr;
    void (*recompute)(void*, void*) = nullptr;
    void (*recompute_need)(void*, void*) = nullptr;
    uint64_t (*know_index)(const void*, const uint32_t*) = nullptr;
    uint32_t (*know_ctx)(uint32_t) = nullptr;
    bool (*know_push)(void*, const void*) = nullptr;
    uint8_t* (*node_by_id)(uint32_t, void*) = nullptr;
    bool (*ui_rebuild)(void*, const void*, void*) = nullptr;
    bool (*reachable)(uint32_t, const void*, void*) = nullptr;
    bool (*node_set)(uint32_t, void*, bool, void*) = nullptr;
    bool (*connected)(const void*, void*) = nullptr;
    int32_t (*points_spent)(const void*, const void*, void*) = nullptr;
    void* (*points_total)(void*, void*, void*, uint32_t, uint32_t) = nullptr;
    bool (*free_skills)() = nullptr;
} G{};
struct FakeGfSub {
    KilnHandle handle = 0;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy_user = nullptr;
};
std::vector<FakeGfSub> gf_subs;
KilnHandle gf_next_handle = 1;
bool gf_admit = true;
bool gf_rejected_sub = false;
bool gf_resolve_knowledge_points = false;
bool gf_fault_know_index = false;  // players.knowledgeIndex answers KILN_GF_ERR_FAULTED, as call() does for a fault
// Capabilities held by the Gate (or off on the build): the core reports every entry gated by one UNAVAILABLE
// (game_functions_core.cpp compute_func_state), so is_resolved() is false. The gate is the catalog's own.
std::vector<std::string> gf_held;
bool fake_gf_held(uint32_t id) {
    for (const auto& f : kiln::gate::functions_schema::kFunctions)
        if (f.stable_id == id)
            return f.capability && *f.capability && std::find(gf_held.begin(), gf_held.end(), f.capability) != gf_held.end();
    return false;
}

bool fake_gf_has(uint32_t id) {
    if (id == gf::items::attrFind::kStableId) return G.attr_find != nullptr;
    if (id == gf::players::attrRecompute::kStableId) return G.recompute != nullptr;
    if (id == gf::items::attrChanged::kStableId) return G.recompute_need != nullptr;
    if (id == gf::players::levelCap::kStableId) return G.level_cap != nullptr;
    if (id == gf::players::skillPointsPerLevel::kStableId) return G.per_level != nullptr;
    if (id == gf::players::xpForLevel::kStableId) return G.xp_for_level != nullptr;
    if (id == gf::players::knowledgeIndex::kStableId) return G.know_index != nullptr;
    if (id == gf::players::knowledgePlayerContext::kStableId) return G.know_ctx != nullptr;
    if (id == gf::players::knowledgeQueuePush::kStableId) return G.know_push != nullptr;
    if (id == gf::players::knowledgePoints::kStableId) return gf_resolve_knowledge_points;
    if (id == gf::skills::nodeById::kStableId) return G.node_by_id != nullptr;
    if (id == gf::players::skillUiRebuild::kStableId) return G.ui_rebuild != nullptr;
    if (id == gf::skills::reachable::kStableId) return G.reachable != nullptr;
    if (id == gf::skills::nodeSet::kStableId) return G.node_set != nullptr;
    if (id == gf::players::skillTreeConnected::kStableId) return G.connected != nullptr;
    if (id == gf::skills::pointsSpent::kStableId) return G.points_spent != nullptr;
    if (id == gf::players::skillPointsTotal::kStableId) return G.points_total != nullptr;
    if (id == gf::respec::freeSkills::kStableId) return G.free_skills != nullptr;
    return false;
}
KilnResult KILN_CALL fake_gf_info(uint32_t id, KilnGameFuncInfo* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->stable_id = id;
    if (fake_gf_held(id)) {
        out->state = KILN_GF_STATE_UNAVAILABLE;
    } else if (fake_gf_has(id)) {
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = 0x1000;
    } else {
        out->state = KILN_GF_STATE_UNRESOLVED;
    }
    return KILN_OK;
}
KilnResult KILN_CALL fake_gf_subscribe(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn, void* user,
                                       KilnHandle* out) {
    if (!gf_admit) {
        gf_rejected_sub = true;
        return KILN_ERR_UNAVAILABLE;
    }
    const KilnHandle h = gf_next_handle++;
    gf_subs.push_back({h, user, desc ? desc->destroy_user : nullptr});
    if (out) *out = h;
    return KILN_OK;
}
KilnResult KILN_CALL fake_gf_unsubscribe(KilnHandle h) {
    for (auto it = gf_subs.begin(); it != gf_subs.end(); ++it) {
        if (it->handle == h) {
            if (it->destroy_user) it->destroy_user(it->user);
            gf_subs.erase(it);
            return KILN_OK;
        }
    }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL fake_gf_call(KilnOwner, uint32_t id, KilnCallFrame* f) {
    auto arg = [&](int i) -> uint64_t { return i < 4 ? f->gpr[i] : f->stack[i - 4]; };
    auto ptr = [&](int i) { return reinterpret_cast<void*>(static_cast<uintptr_t>(arg(i))); };
    auto u32 = [&](int i) { return static_cast<uint32_t>(arg(i)); };
    if (id == gf::items::attrFind::kStableId && G.attr_find) {
        f->rax = reinterpret_cast<uintptr_t>(G.attr_find(ptr(0), u32(1), ptr(2)));
        return KILN_OK;
    }
    if (id == gf::players::attrRecompute::kStableId && G.recompute) {
        G.recompute(ptr(0), ptr(1));
        return KILN_OK;
    }
    if (id == gf::items::attrChanged::kStableId && G.recompute_need) {
        G.recompute_need(ptr(0), ptr(1));
        return KILN_OK;
    }
    if (id == gf::players::levelCap::kStableId && G.level_cap) {
        f->rax = G.level_cap(ptr(0));
        return KILN_OK;
    }
    if (id == gf::players::skillPointsPerLevel::kStableId && G.per_level) {
        f->rax = G.per_level(ptr(0));
        return KILN_OK;
    }
    if (id == gf::players::xpForLevel::kStableId && G.xp_for_level) {
        f->rax = G.xp_for_level(u32(0), ptr(1));
        return KILN_OK;
    }
    if (id == gf::players::knowledgeIndex::kStableId && gf_fault_know_index) return KILN_GF_ERR_FAULTED;
    if (id == gf::players::knowledgeIndex::kStableId && G.know_index) {
        f->rax = G.know_index(ptr(0), static_cast<const uint32_t*>(ptr(1)));
        return KILN_OK;
    }
    if (id == gf::players::knowledgePlayerContext::kStableId && G.know_ctx) {
        f->rax = G.know_ctx(u32(0));
        return KILN_OK;
    }
    if (id == gf::players::knowledgeQueuePush::kStableId && G.know_push) {
        f->rax = G.know_push(ptr(0), ptr(1)) ? 1u : 0u;
        return KILN_OK;
    }
    if (id == gf::skills::nodeById::kStableId && G.node_by_id) {
        f->rax = reinterpret_cast<uintptr_t>(G.node_by_id(u32(0), ptr(1)));
        return KILN_OK;
    }
    if (id == gf::players::skillUiRebuild::kStableId && G.ui_rebuild) {
        f->rax = G.ui_rebuild(ptr(0), ptr(1), ptr(2)) ? 1u : 0u;
        return KILN_OK;
    }
    if (id == gf::skills::reachable::kStableId && G.reachable) {
        f->rax = G.reachable(u32(0), ptr(1), ptr(2)) ? 1u : 0u;
        return KILN_OK;
    }
    if (id == gf::skills::nodeSet::kStableId && G.node_set) {
        f->rax = G.node_set(u32(0), ptr(1), arg(2) != 0, ptr(3)) ? 1u : 0u;
        return KILN_OK;
    }
    if (id == gf::players::skillTreeConnected::kStableId && G.connected) {
        f->rax = G.connected(ptr(0), ptr(1)) ? 1u : 0u;
        return KILN_OK;
    }
    if (id == gf::skills::pointsSpent::kStableId && G.points_spent) {
        f->rax = static_cast<uint64_t>(static_cast<uint32_t>(G.points_spent(ptr(0), ptr(1), ptr(2))));
        return KILN_OK;
    }
    if (id == gf::players::skillPointsTotal::kStableId && G.points_total) {
        f->rax = reinterpret_cast<uintptr_t>(G.points_total(ptr(0), ptr(1), ptr(2), u32(3), u32(4)));
        return KILN_OK;
    }
    if (id == gf::respec::freeSkills::kStableId && G.free_skills) {
        f->rax = G.free_skills() ? 1u : 0u;
        return KILN_OK;
    }
    return KILN_ERR_UNAVAILABLE;
}
void init_fake_gf() {
    g_knowledge_hook.reset();
    for (auto& s : gf_subs) {
        if (s.destroy_user) s.destroy_user(s.user);
    }
    gf_subs.clear();
    gf_admit = true;
    gf_rejected_sub = false;
    gf_resolve_knowledge_points = false;
    gf_fault_know_index = false;
    gf_held.clear();
    gf_api = {};
    gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
    gf_api.info = &fake_gf_info;
    gf_api.subscribe = &fake_gf_subscribe;
    gf_api.unsubscribe = &fake_gf_unsubscribe;
    gf_api.call = &fake_gf_call;
    gf::bind(&gf_api);
}
uint32_t wrap_state = KILN_WRAP_PENDING, wrap_disabled = KILN_WRAP_OK;
uint32_t cap_value = 60;
bool fault_iteration = false;
int marks = 0;
int world_token = 0, reg_token = 0, bal_token = 0;
struct LevelBlock {
    uint32_t hash = H_LEVEL;
    uint16_t offset = 8;
    uint8_t flags = 1, count = 2;
    uint32_t level = 50, maximum = 50;
} level_block;
struct ExperienceBlock {
    uint32_t hash = H_EXPERIENCE;
    uint16_t offset = 8;
    uint8_t flags = 1, count = 3;
    uint32_t earned = 2000, pending = 17, need = 100;
} exp_block;
uint64_t iterator[40]{};

void* fake_find(void* out, uint32_t id, void*) {
    static uint8_t info[16];
    const uint32_t hash = id == L.attr_level || id == g_attr_level_max ? H_LEVEL : H_EXPERIENCE;
    const uint16_t slot = id == g_attr_level_max ? 1 : id == L.attr_need ? 2 : 0;
    std::memset(info, 0, sizeof info);
    std::memcpy(info, &hash, 4);
    std::memcpy(info + 12, &slot, 2);
    std::memset(out, 0, 16);
    auto* ptr = info;
    std::memcpy(static_cast<uint8_t*>(out) + 8, &ptr, 8);
    return out;
}
void fake_recompute(void* block, void*) {
    if (block == &level_block) level_block.level = std::min(level_block.level, level_block.maximum);
}
void reset_runtime() {
    logs.clear();
    fault_iteration = false;
    marks = 0;
    for (auto* a : {&g_rstats.characters, &g_rstats.unreachable, &g_rstats.max_written, &g_rstats.need_written, &g_rstats.clamped,
                    &g_rstats.wrap, &g_rstats.program})
        a->store(0);
    for (auto& a : g_rstats.problems) a.store(0);
    g_refresh.reset();
    g_wrap = 1;
    g_wrap_given_up = g_wrap_active_logged = g_parked_logged = false;
    g_wrap_ready = false;
    g_wrap_broken = 0;
    g_wrap_reason = "stage pending";
    wrap_state = KILN_WRAP_PENDING;
    wrap_disabled = KILN_WRAP_OK;
    g_level_ok = g_program_ok = true;
    g_prog = 2;
    init_fake_gf();
    G = {};
    F = {};
    g_attr_level_max = 0x638a979a;
    L.attr_level = 0x724bf568;
    L.attr_need = 0x04723f62;
    G.attr_find = &fake_find;
    G.level_cap = +[](void*) { return cap_value; };
    G.per_level = +[](void*) { return 2u; };
    G.xp_for_level = +[](uint32_t lv, void*) { return lv * 2; };
    G.recompute = G.recompute_need = &fake_recompute;
    F.attr_find = F.level_cap = F.per_level = F.xp_for_level = F.recompute = F.recompute_need = true;
    level_block = LevelBlock{};
    exp_block = ExperienceBlock{};
    cap_value = 60;
    s_level = 1, s_exp = 7, s_reg = 13, s_bal = 14;
    std::memset(iterator, 0, sizeof iterator);
    iterator[s_level] = reinterpret_cast<uintptr_t>(&level_block);
    iterator[s_exp] = reinterpret_cast<uintptr_t>(&exp_block);
    iterator[s_level + 5] = iterator[s_exp + 5] = 1;
    iterator[s_reg] = reinterpret_cast<uintptr_t>(&reg_token);
    iterator[s_bal] = reinterpret_cast<uintptr_t>(&bal_token);
    api = {};
    api.log = +[](KilnOwner, int32_t, KilnStr s) { logs.emplace_back(s.ptr, s.len); };
    api.on_tick_thread = +[] { return true; };
    api.server_world = +[] { return reinterpret_cast<uintptr_t>(&world_token); };
    api.singleton = +[](uintptr_t, KilnStr) { return reinterpret_cast<uintptr_t>(&bal_token); };
    world_api = {};
    world_api.header.size = sizeof world_api;
    world_api.program_info = +[](KilnHandle, KilnProgramInfo* out) -> KilnResult { out->state = KILN_PROGRAM_ACTIVE; return KILN_OK; };
    world_api.game_wrap_info = +[](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = wrap_state;
        out->disabled = wrap_disabled;
        return KILN_OK;
    };
    world_api.mark_written = +[](KilnProgramCtx*, const uint64_t*) { ++marks; };
    world_api.game_program_unwrap = +[](KilnHandle) -> KilnResult { return KILN_OK; };
    w_level = 0, w_exp = 1, w_reg = 0, w_bal = 1;
    world_api.game_slice_iterate = +[](KilnGameSlice*, KilnSliceEntityFn each, void* user) -> KilnResult {
        if (fault_iteration) throw 1;  // kiln.world catches this outside refresh_stage, just as its SEH guard does
        each(iterator, 0, 1, user);
        return KILN_OK;
    };
    world_api.game_slice_slot = +[](KilnGameSlice*, const uint64_t*, int32_t list, int32_t i, uint32_t* n, uint8_t* writable) -> void* {
        *writable = list == KILN_GAME_LIST_WRITE;
        *n = list == KILN_GAME_LIST_WRITE ? (i == w_level ? 16 : 20) : 0;
        if (list == KILN_GAME_LIST_WRITE) return i == w_level ? static_cast<void*>(&level_block) : &exp_block;
        return i == w_reg ? &reg_token : &bal_token;
    };
    world_api.game_slice_mark = +[](KilnGameSlice*, const uint64_t*, int32_t, int32_t) -> KilnResult { ++marks; return KILN_OK; };
    g_api = &api;
    W = &world_api;
    g_caps = nullptr;
}
int fallback_notes() {
    return static_cast<int>(std::count_if(logs.begin(), logs.end(), [](const auto& s) {
        return s.find("level cap refresh runs one step late (wrap unavailable: ") != std::string::npos;
    }));
}
void late_batch_logs_fallback() {
    reset_runtime();
    live_balance_pre();  // players' Pre has already run; the stage is still pending
    progression_balance_changed();  // a later tick callback applies the batch
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(level_block.maximum == 60 && exp_block.earned == 2000 && exp_block.pending == 17);
    live_balance_pre();  // the completed program revision is settled here
    CHECK(fallback_notes() == 1);
    progression_balance_changed();
    prog_each(nullptr, iterator, 1, nullptr);
    live_balance_pre();
    CHECK(fallback_notes() == 1);  // not again in this world
    g_refresh.reset();
    progression_balance_changed();
    prog_each(nullptr, iterator, 1, nullptr);
    live_balance_pre();
    CHECK(fallback_notes() == 2);  // a new world's first fallback says so again
}
void fault_after_an_earlier_slice_keeps_the_revision(uint32_t disabled) {
    reset_runtime();
    wrap_state = KILN_WRAP_ACTIVE;
    live_balance_pre();
    progression_balance_changed();
    KilnGameSlice slice{};
    slice.world_kind = KILN_WORLD_SERVER;
    slice.count = 1;
    refresh_stage(&slice, nullptr);  // the first slice completes, recording ran_wrap_
    CHECK(level_block.maximum == 60 && g_refresh.wrap_pending() != 0);
    level_block = LevelBlock{};  // a second slice's character still has the old maximum
    fault_iteration = true;
    try {
        refresh_stage(&slice, nullptr);
    } catch (...) {
        wrap_disabled = disabled;  // kiln.world disables a faulting or over-budget stage outside the callback
    }
    live_balance_pre();
    CHECK(g_refresh.program_pending() != 0 && g_refresh.wrap_pending() == 0);
    prog_each(nullptr, iterator, 2, nullptr);
    CHECK(level_block.maximum == 60);  // the failed slice's character must still get its refresh
    CHECK(fallback_notes() == 1);
}
void production_wrap_and_program_do_not_both_refresh() {
    reset_runtime();
    wrap_state = KILN_WRAP_ACTIVE;
    live_balance_pre();
    progression_balance_changed();
    KilnGameSlice slice{};
    slice.world_kind = KILN_WORLD_SERVER;
    slice.count = 1;
    refresh_stage(&slice, nullptr);
    CHECK(level_block.maximum == 60 && marks == 1);  // already corrected before the original update can run
    CHECK(exp_block.earned == 2000 && exp_block.pending == 17 && exp_block.need == 100);
    // Model only the original's increment/subtraction. The callback itself above is production, not the pure test's model.
    level_block.level = std::min(level_block.level + 1, level_block.maximum);
    exp_block.earned -= exp_block.need;
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(level_block.level == 51 && exp_block.earned == 1900 && marks == 1 && g_rstats.characters == 1);
    live_balance_pre();
    CHECK(g_refresh.wrap_pending() == 0 && fallback_notes() == 0);
    world_api.game_slice_iterate = nullptr;  // an idle stage must not even try to enumerate
    refresh_stage(nullptr, nullptr);
    CHECK(marks == 1);
}
void refused_and_pending_stages_use_the_program() {
    for (uint32_t state : {KILN_WRAP_PENDING, KILN_WRAP_REFUSED, KILN_WRAP_REMOVED}) {
        reset_runtime();
        wrap_state = state;
        g_refresh.arm(true, true);  // a notification before this Pre saw the old readiness
        live_balance_pre();
        CHECK(g_refresh.wrap_pending() == 0 && g_refresh.program_pending() != 0);
        CHECK(fallback_notes() == 1);
        prog_each(nullptr, iterator, 1, nullptr);
        CHECK(level_block.maximum == 60 && marks == 1);
    }
}
void widening_layout_does_not_need_grant_or_singleton_wrapper() {
    reset_runtime(); G = {}; F = {}; L = {};
    api.feature = +[](KilnStr name) { return std::string_view(name.ptr, name.len) == "players.knowledge_points_wide"; };
    G.know_index = +[](const void*, const uint32_t*) { return uint64_t{0}; };
    gf_resolve_knowledge_points = true;
    static const void* internal = nullptr;
    gf_admit = false;
    gf_rejected_sub = false;
    api.size = sizeof api;
    api.service = +[](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_GATE_FUNCTIONS_SERVICE) return &gf_api;
        return internal;
    };
    api.register_service = +[](KilnOwner, KilnStr name, const void* t) -> KilnResult {
        if (std::string_view(name.ptr, name.len) == KILN_PROGRESSION_INTERNAL_SERVICE) internal = t;
        return KILN_OK;
    };
    api.constant = +[](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "players/know.system") return KILN_ERR_UNAVAILABLE;
        *out = n == "players/know.block_stride" ? 144 : n == "players/know.reward_amount" ? 4 : 8;
        return KILN_OK;
    };
    kiln::progression::main(&api, 0);
    CHECK(gf_rejected_sub && internal && !knowledge_points_wide(&api));  // symbols resolved, installation rejected
    gf_admit = true;
    kiln::progression::main(&api, 0);
    CHECK(knowledge_points_wide(&api));  // visible after module main, before either ready callback
    g_knowledge_hook.reset();
    gf_admit = false;
    CHECK(F.know_index && L.know_stride == 144 && L.know_data == 8);
    CHECK(!g_know_ok && !g_level_ok && !g_skills_ok);
}
void external_per_level_change_refreshes_readout() {
    reset_runtime();
    g_balance.initialize({60, 2});
    g_w.world = api.server_world(); g_w.looked = true; g_w.balancing = &bal_token;
    G.per_level = +[](void*) { return 7u; };
    F.per_level = true;
    W = nullptr; g_wrap = 0; g_wrap_given_up = true;
    pre(1);
    CHECK(g_balance.values().per_level == 7);
    CHECK(g_balance.values().points_from_level(3) == 14);
    g_w = {};
}
void wide_sum_reads_effective_resource() {
    reset_runtime();
    uint8_t sys[64]{}, data[32]{}, resource[128]{}, block[64]{};
    uint64_t values[78]; std::fill(std::begin(values), std::end(values), 1);
    struct Reward { uint32_t id; uint8_t amount, padding[3]; };
    std::vector<Reward> rewards(78);
    for (size_t i = 0; i < rewards.size(); ++i) rewards[i] = {static_cast<uint32_t>(i), 10, {}};
    // Fake pointers use the same relative-list representation as the game; keep list and header in one allocation.
    std::vector<uint8_t> bytes(16 + rewards.size() * sizeof(Reward));
    const int32_t rel = 16; const uint32_t count = 78;
    std::memcpy(bytes.data(), &rel, 4); std::memcpy(bytes.data() + 4, &count, 4);
    std::memcpy(bytes.data() + rel, rewards.data(), rewards.size() * sizeof(Reward));
    (void)resource;
    auto putptr = [](uint8_t* at, const void* p) { std::memcpy(at, &p, sizeof p); };
    L.know_single = 0; L.know_blocks = 8; L.know_data = 16; L.know_res = 0; L.know_points = 0;
    L.know_stride = sizeof block; L.know_valid = 0; L.know_cap = 8; L.know_values = 16;
    g_reward_amount = 4; g_reward_stride = sizeof(Reward);
    sys[0] = 1; block[0] = 1;
    putptr(sys + 8, block); putptr(sys + 16, data); putptr(data, bytes.data()); putptr(block + 16, values);
    const uint64_t cap = 78; std::memcpy(block + 8, &cap, sizeof cap);
    G.know_index = +[](const void*, const uint32_t* id) { return uint64_t{*id}; };
    F.know_index = true;
    uint32_t entity = 1; KnowledgePointsResult out{};
    CHECK(hk_knowledge_points(&out, sys, &entity) == &out && out.error == 0 && out.value == 780);
    std::fill(values + 27, values + 78, 0);
    hk_knowledge_points(&out, sys, &entity);
    CHECK(out.error == 0 && out.value == 270);
    bytes[16 + 4] = 5;  // a replacement/effective table value is read afresh, not g_know's setup cache
    hk_knowledge_points(&out, sys, &entity);
    CHECK(out.error == 0 && out.value == 265);
    // served-knowledge-writes (KILN_ASSET_PUT_GAME_LAYOUT): the sum first asks kiln.assets to carry the reward table's range of
    // the served copy in step with the game's copy, so an amount another mod wrote to the game's copy just before counts now
    static const void* carry_data = nullptr;
    static size_t carry_offset = 0, carry_length = 0;
    static int carry_calls = 0;
    static uint8_t* carry_amount = nullptr;
    carry_amount = bytes.data() + 16 + 4;  // entry 0's amount (5 above): the carried value (another mod's 30)
    static KilnAssetsInternalApi carry{};
    carry.header = {sizeof carry, KILN_ASSETS_INTERNAL_VERSION};
    carry.carry_now = +[](const void* d, size_t offset, size_t length) -> uint32_t {
        carry_data = d, carry_offset = offset, carry_length = length, ++carry_calls;
        *carry_amount = 30;
        return 1;
    };
    // and declares the amounts numeric scalars, once per copy (what kiln.assets carries where kiln.types has no map)
    static size_t declared_offset = 0, declared_length = 0, declared_stride = 0, declared_count = 0;
    static int declared_calls = 0;
    static bool declared_published_early = false;
    carry.carry_scalars = +[](const void* d, size_t offset, size_t length, size_t stride, size_t count) -> uint32_t {
        if (d == carry_data || !carry_data) declared_offset = offset, declared_length = length, declared_stride = stride, declared_count = count;
        declared_published_early |= g_rewards_declared.load(std::memory_order_acquire) == d;
        ++declared_calls;
        return 1;
    };
    g_rewards_declared.store(nullptr);
    g_assets_internal.store(&carry);
    hk_knowledge_points(&out, sys, &entity);
    CHECK(carry_calls == 1 && carry_data == bytes.data() && carry_offset == 16 && carry_length == 78 * sizeof(Reward));
    CHECK(out.error == 0 && out.value == 290);  // 265 - 5 + 30: the carried amount, in the same call
    CHECK(declared_calls == 1 && declared_offset == 16 + 4 && declared_length == 1 && declared_stride == sizeof(Reward) && declared_count == 78);
    hk_knowledge_points(&out, sys, &entity);
    CHECK(carry_calls == 2 && declared_calls == 1);  // declared once for the copy
    CHECK(!declared_published_early);  // another reader must not skip declaration before this callback finishes
    static int declaration_attempts = 0;
    carry.carry_scalars = +[](const void*, size_t, size_t, size_t, size_t) -> uint32_t { return ++declaration_attempts > 1; };
    g_rewards_declared.store(nullptr);
    hk_knowledge_points(&out, sys, &entity);
    CHECK(g_rewards_declared.load() != bytes.data());  // a refused declaration is not cached as ready
    hk_knowledge_points(&out, sys, &entity);
    CHECK(declaration_attempts == 2 && g_rewards_declared.load() == bytes.data());
    g_assets_internal.store(nullptr);
    // a lookup that faults fails the whole sum (the game's knowledge error), as the base's direct call under the same
    // guard did; never a short sum with error 0, which the join check would read as fewer points than the save spent
    gf_fault_know_index = true;
    out = KnowledgePointsResult{};
    hk_knowledge_points(&out, sys, &entity);
    CHECK(out.error == 1 && out.value == 0 && out.reserved == 0);
    gf_fault_know_index = false;
    block[0] = 0; hk_knowledge_points(&out, sys, &entity);
    CHECK(out.error == 1 && out.value == 0 && out.reserved == 0);
}
void changed_rewards_grant_points_not_flags() {
    reset_runtime();
    uint8_t knowledge[32]{}, system[32]{}, block[32]{};
    const uintptr_t sys = reinterpret_cast<uintptr_t>(system), blocks = reinterpret_cast<uintptr_t>(block);
    L.know_system = 0; L.know_single = 0; L.know_blocks = 8; L.know_valid = 0; L.know_stride = 32;
    L.know_cap = 8; L.know_values = 16;
    system[0] = 1; block[0] = 1;
    std::memcpy(knowledge, &sys, sizeof sys);
    std::memcpy(system + 8, &blocks, sizeof blocks);
    g_know_ok = true;
    G.know_index = +[](const void*, const uint32_t*) { return uint64_t{0}; };  // cap 0: every flag unowned
    G.know_ctx = +[](uint32_t) { return 0u; };
    static uint32_t granted;
    granted = 0;
    G.know_push = +[](void*, const void* op) { uint32_t id; std::memcpy(&id, op, 4); granted += id == 3 ? 5 : 2; return true; };
    F.know_index = F.know_ctx = F.know_push = true;
    g_know = {{1, 2}, {2, 2}, {3, 5}};
    Pending q{}; q.req.value = 5;
    Ctx x{}; x.know = knowledge;
    CHECK(read(1, Comps{}, x, 0).points_givable == 9);
    std::set<uint32_t> reserved;
    apply_points(q, x, nullptr, 1, reserved);
    CHECK(q.res.applied == 5 && granted == 5);
    q = {}; q.req.value = 3; granted = 0;
    reserved.clear();
    apply_points(q, x, nullptr, 1, reserved);
    CHECK(q.res.applied == 2 && granted == 2);

    // The trigger queue accepts writes immediately but the game doesn't consume them between requests in this callback.
    s_know = 16; s_queue = 17;
    iterator[s_know] = reinterpret_cast<uintptr_t>(knowledge);
    iterator[s_queue] = 1;
    g_know = {{3, 5}};
    granted = 0;
    g_queue.clear(); g_applied.clear();
    Pending request{}; request.req.op = KILN_PROG_OP_GIVE_POINTS; request.req.entity = 1; request.req.value = 5;
    g_queue.push_back(request); g_queue.push_back(request);
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(g_applied.size() == 2 && g_applied[0].res.applied == 5 && g_applied[1].res.applied == 0 && granted == 5);
    g_applied.clear();
    s_know = s_queue = -1;
    g_know.clear();
}
// respec-apis: t_plan runs the game's functions on a copy of the player's UnlockedSkillNodes and leaves the player's alone.
// The fake "game": node 0xa (index 0, cost 1) hangs on a root, 0xb (index 1, cost 2, 3 levels) on 0xa.
alignas(8) uint8_t plan_unlocked[kUnlockedSize];
uint8_t plan_node_a[kNodeSize], plan_node_b[kNodeSize];
int plan_index(uint32_t id) { return id == 0xa ? 0 : id == 0xb ? 1 : -1; }
void plan_fixture() {
    reset_runtime();
    std::memset(plan_unlocked, 0, sizeof plan_unlocked);
    plan_unlocked[0] = 1;  // initialized
    std::memset(plan_node_a, 0, sizeof plan_node_a);
    std::memset(plan_node_b, 0, sizeof plan_node_b);
    plan_node_a[kN_Cost] = 1, plan_node_a[kN_Type] = 3;
    plan_node_b[kN_Cost] = 2, plan_node_b[kN_Type] = 3, plan_node_b[kN_MaxLevel] = 3;
    world_api.component = +[](KilnEntity e, uint32_t hash, uint32_t* n) -> const void* {
        if (e != 1) return nullptr;
        if (hash == H_LEVEL) return *n = kLevelSize, static_cast<const void*>(&level_block);
        if (hash == H_EXPERIENCE) return *n = kExperienceSize, static_cast<const void*>(&exp_block);
        if (hash == H_UNLOCKED) return *n = kUnlockedSize, static_cast<const void*>(plan_unlocked);
        return nullptr;
    };
    api.service = +[](KilnStr, uint32_t) -> const void* { return nullptr; };
    G.node_by_id = +[](uint32_t id, void*) -> uint8_t* { return id == 0xa ? plan_node_a : id == 0xb ? plan_node_b : nullptr; };
    G.ui_rebuild = +[](void* ui, const void* unlocked, void*) {
        auto* u = static_cast<const uint8_t*>(unlocked);
        uint64_t mask = 0;
        auto* levels = static_cast<uint8_t*>(ui) + kUi_Levels;
        for (size_t i = 0; i < kU_Count; ++i) {
            uint32_t id;
            std::memcpy(&id, u + kU_Known + i * 4, 4);
            const int at = plan_index(id);
            const uint8_t lv = id == 0xb ? static_cast<uint8_t>(u[kU_Levels + i] >> 5) : 1;
            if (at >= 0 && lv) mask |= uint64_t{1} << at, levels[at] = lv;
        }
        std::memcpy(ui, &mask, 8);
        return true;
    };
    G.reachable = +[](uint32_t id, const void* ui, void*) {
        uint64_t mask;
        std::memcpy(&mask, ui, 8);
        return id == 0xa || (id == 0xb && (mask & 1));
    };
    G.node_set = +[](uint32_t id, void* unlocked, bool unlock, void*) {
        auto* u = static_cast<uint8_t*>(unlocked);
        if (!unlock) return false;
        int slot = -1, free = -1;
        for (size_t i = 0; i < kU_Count; ++i) {
            uint32_t v;
            std::memcpy(&v, u + kU_Known + i * 4, 4);
            if (v == id) slot = static_cast<int>(i);
            if (!v && free < 0) free = static_cast<int>(i);
        }
        if (slot < 0) {
            if (free < 0) return false;
            slot = free;
            std::memcpy(u + kU_Known + slot * 4, &id, 4);
            if (id != 0xb) return true;
        }
        if (id != 0xb || (u[kU_Levels + slot] >> 5) >= 3) return false;
        u[kU_Levels + slot] = static_cast<uint8_t>(u[kU_Levels + slot] + 0x20);
        return true;
    };
    G.connected = +[](const void*, void*) { return true; };
    G.points_spent = +[](const void* masks, const void* levels, void*) -> int32_t {
        uint64_t mask;
        std::memcpy(&mask, masks, 8);
        return static_cast<int32_t>((mask & 1) + ((mask & 2) ? 2 * static_cast<const uint8_t*>(levels)[1] : 0));
    };
    G.points_total = +[](void* out, void*, void*, uint32_t, uint32_t) -> void* {
        static_cast<uint8_t*>(out)[0] = 0;
        const uint32_t total = 6;
        std::memcpy(static_cast<uint8_t*>(out) + 8, &total, 4);
        return out;
    };
    F.node_by_id = F.ui_rebuild = F.reachable = F.node_set = F.connected = F.points_spent = F.points_total = true;
    g_skills_ok = true;
    g_know_ok = false;  // the givable points are not part of the plan
    g_w.world = api.server_world();
    g_w.looked = true;
    alignas(8) static uint8_t no_nodes[0x40]{};  // a SkillTree whose resource is not there
    g_w.tree = no_nodes, g_w.knowledge = &bal_token, g_w.attr_reg = &reg_token, g_w.balancing = &bal_token;
}
void plan_runtime_reads_a_copy() {
    plan_fixture();
    // the player has 0xa: raising 0xb to 2 costs 4 more of 6 (1 spent)
    const uint32_t a = 0xa;
    std::memcpy(plan_unlocked + kU_Known, &a, 4);
    uint8_t before[kUnlockedSize];
    std::memcpy(before, plan_unlocked, sizeof before);
    const KilnSkillPlanEntry build[] = {{0xb, 2}, {0xa, 1}};
    KilnSkillPlanResult r{};
    r.size = sizeof r;
    uint32_t order[8] = {};
    CHECK(t_plan(1, build, 2, &r, order, 8) == KILN_OK);
    CHECK(r.problem == KILN_PLAN_OK && r.steps == 2 && order[0] == 0xb && order[1] == 0xb);
    CHECK(r.need == 5 && r.have == 6);
    CHECK(std::memcmp(before, plan_unlocked, sizeof before) == 0);  // the player's own list: untouched
    CHECK(marks == 0);  // the read did not announce any player-component write
    // Replay the returned order through the production Unlock implementation, with force off, not just the pure model.
    Comps player_comps{};
    CHECK(comps_of(1, &player_comps));
    const Ctx context{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge};
    for (uint32_t i = 0; i < r.steps; ++i) {
        Pending q{};
        q.req.op = KILN_PROG_OP_UNLOCK;
        q.req.node = order[i];
        q.res.before = read(1, player_comps, context, 0);
        apply_skill(q, player_comps, context, 1, nullptr, iterator);
        CHECK(q.res.status == KILN_OK && q.res.applied == 1);
    }
    CHECK(read(1, player_comps, context, 0).points_spent == 5);
    std::memcpy(plan_unlocked, before, sizeof before);
    CHECK(t_plan(2, build, 2, &r, order, 8) == KILN_OK && r.problem == KILN_PLAN_NOT_A_PLAYER);
    plan_unlocked[0] = 0;
    CHECK(t_plan(1, build, 2, &r, order, 8) == KILN_OK && r.problem == KILN_PLAN_UNAVAILABLE);
    plan_unlocked[0] = 1;
    // level 3 costs 7 of 6; a build without 0xa needs a reset first; too small an order buffer says how long
    const KilnSkillPlanEntry three[] = {{0xa, 1}, {0xb, 3}};
    CHECK(t_plan(1, three, 2, &r, order, 8) == KILN_OK && r.problem == KILN_PLAN_NOT_ENOUGH_POINTS && r.need == 7 && r.have == 6);
    const KilnSkillPlanEntry without[] = {{0xb, 1}};
    CHECK(t_plan(1, without, 1, &r, order, 8) == KILN_OK && r.problem == KILN_PLAN_NEEDS_RESET && r.node == 0xa && r.current == 1);
    CHECK(t_plan(1, build, 2, &r, order, 1) == KILN_ERR_BUFFER_TOO_SMALL && r.steps == 2);
    CHECK(std::memcmp(before, plan_unlocked, sizeof before) == 0);
    // not on the tick thread, a bad size: refused before anything is read
    api.on_tick_thread = +[] { return false; };
    CHECK(t_plan(1, build, 2, &r, order, 8) == KILN_ERR_WRONG_THREAD);
    api.on_tick_thread = +[] { return true; };
    r.size = 8;
    CHECK(t_plan(1, build, 2, &r, order, 8) == KILN_ERR_INVALID_ARGUMENT);
    world_api.component = nullptr;
    g_skills_ok = false;
    g_w = World{};
}

// unlock-pricing (owner 12-02): Kiln's Unlock (force off) charges what the game's own unlock charges under the player's
// rules. A fake kiln.skills plays its cost hooks: cost_unlock prices a level (cost_ledger.h's rule) and notes it, the
// "hooked" NodeSet records a noted level's discount, the "hooked" PointsSpent counts what was paid.
struct FakeSkills {
    float factor = 1.0f;
    struct Note {
        bool on = false;
        uint32_t node = 0;
        uint16_t discount = 0;
    } note;
    int32_t recorded = 0;  // the record's discounts
    int notes = 0, prices = 0;
    KilnEntity scope = 0;
} fs;
KilnSkillsApi fake_skills{};
decltype(G.node_set) game_node_set = nullptr;
decltype(G.points_spent) game_points_spent = nullptr;
uint16_t fake_price(uint32_t id) { return id == 0xa ? plan_node_a[kN_Cost] : id == 0xb ? plan_node_b[kN_Cost] : 0; }
void use_fake_skills() {
    fs = FakeSkills{};
    fake_skills = KilnSkillsApi{};
    fake_skills.header = {sizeof(KilnSkillsApi), KILN_SKILLS_VERSION};
    fake_skills.shadow_on = +[]() -> uint32_t { return 1; };
    fake_skills.shadow_scope = +[](uint32_t, KilnEntity e) -> KilnResult {
        fs.scope = e;
        fs.note.on = false;
        return KILN_OK;
    };
    fake_skills.shadow_level = +[](uint32_t, KilnEntity, uint32_t, uint32_t*, uint32_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    fake_skills.shadow_get = +[](uint32_t, KilnEntity, KilnSkillsShadowEntry*, uint32_t, uint32_t* n) -> KilnResult {
        *n = 0;
        return KILN_OK;
    };
    fake_skills.cost_unlock = +[](uint32_t, KilnEntity e, uint32_t node, void*, int32_t note, uint32_t* paid) -> KilnResult {
        if (note && fs.scope != e) return KILN_ERR_INVALID_ARGUMENT;
        const uint16_t price = fake_price(node);
        *paid = kiln::skills::cost::paid(price, fs.factor);
        ++fs.prices;
        if (note) ++fs.notes, fs.note = {true, node, kiln::skills::cost::discount(price, fs.factor)};
        return KILN_OK;
    };
    api.service = +[](KilnStr name, uint32_t) -> const void* {
        return std::strncmp(name.ptr, KILN_SKILLS_SERVICE, name.len) == 0 ? &fake_skills : nullptr;
    };
    game_node_set = G.node_set;
    game_points_spent = G.points_spent;
    G.node_set = +[](uint32_t id, void* unlocked, bool unlock, void* tree) {
        const auto n = fs.note;
        fs.note.on = false;
        const bool ok = game_node_set(id, unlocked, unlock, tree);
        if (ok && unlock && n.on && n.node == id) fs.recorded += n.discount;
        return ok;
    };
    G.points_spent = +[](const void* masks, const void* levels, void* tree) -> int32_t {
        return game_points_spent(masks, levels, tree) - (fs.scope ? fs.recorded : 0);
    };
}
uint32_t points_total = 6;
void points_total_is(uint32_t v) {
    points_total = v;
    G.points_total = +[](void* out, void*, void*, uint32_t, uint32_t) -> void* {
        static_cast<uint8_t*>(out)[0] = 0;
        std::memcpy(static_cast<uint8_t*>(out) + 8, &points_total, 4);
        return out;
    };
    F.points_total = true;
}
KilnProgressionResult unlock(uint32_t node, bool force = false) {
    Comps c{};
    CHECK(comps_of(1, &c));
    const Ctx context{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge};
    Pending q{};
    q.req.op = KILN_PROG_OP_UNLOCK;
    q.req.node = node;
    q.req.flags = force ? KILN_PROG_FORCE : 0;
    q.res.before = read(1, c, context, 0);
    apply_skill(q, c, context, 1, nullptr, iterator);
    return q.res;
}
int64_t spent_now() {
    Comps c{};
    comps_of(1, &c);
    return read(1, c, Ctx{g_w.attr_reg, g_w.balancing, g_w.tree, g_w.knowledge}, 0).points_spent;
}
void give_player_a() {
    std::memset(plan_unlocked + kU_Known, 0, kU_Count * 4);
    std::memset(plan_unlocked + kU_Levels, 0, kU_Count);
    const uint32_t a = 0xa;
    std::memcpy(plan_unlocked + kU_Known, &a, 4);
}
void teardown_plan() {
    G.free_skills = nullptr;
    F.free_skills = false;
    world_api.component = nullptr;
    api.service = +[](KilnStr, uint32_t) -> const void* { return nullptr; };
    g_skills_ok = false;
    g_w = World{};
}

void unlock_without_a_rule_is_the_game_price() {
    plan_fixture();
    use_fake_skills();
    points_total_is(6);
    give_player_a();  // 1 spent; 0xb costs 2 a level
    auto r = unlock(0xb);
    CHECK(r.status == KILN_OK && r.applied == 1 && spent_now() == 3);
    r = unlock(0xb);
    CHECK(r.status == KILN_OK && spent_now() == 5);
    r = unlock(0xb);  // 5 + 2 > 6
    CHECK(r.status == KILN_ERR_INVALID_ARGUMENT && std::strstr(r.reason, "needs 2 skill point(s), 1 available"));
    CHECK(fs.recorded == 0);
    teardown_plan();
}

void unlock_under_a_factor_pays_the_rule_price() {
    plan_fixture();
    use_fake_skills();
    points_total_is(4);
    give_player_a();
    fs.factor = 0.5f;  // 0xb: 1 a level
    // the plan: 0xb to 3 costs 3 more, 4 in all: ok (at the game's price 7 > 4: refused before)
    const KilnSkillPlanEntry build[] = {{0xa, 1}, {0xb, 3}};
    KilnSkillPlanResult pr{};
    pr.size = sizeof pr;
    uint32_t order[8] = {};
    CHECK(t_plan(1, build, 2, &pr, order, 8) == KILN_OK);
    CHECK(pr.problem == KILN_PLAN_OK && pr.steps == 3 && pr.need == 4 && pr.have == 4);
    for (uint32_t i = 0; i < pr.steps && i < 8; ++i) {
        const auto r = unlock(order[i]);
        CHECK(r.status == KILN_OK && r.applied == 1);
    }
    CHECK(fs.notes == 3 && fs.recorded == 3);  // every level recorded with its discount, as the game's unlock records it
    CHECK(spent_now() == 4);                   // the points count what was paid
    // a factor that still leaves too few points: the plan and Unlock agree
    give_player_a();
    fs.recorded = 0;
    points_total_is(3);
    CHECK(t_plan(1, build, 2, &pr, order, 8) == KILN_OK && pr.problem == KILN_PLAN_NOT_ENOUGH_POINTS && pr.need == 4 &&
          pr.have == 3);
    CHECK(unlock(0xb).status == KILN_OK && unlock(0xb).status == KILN_OK);
    const auto r = unlock(0xb);
    CHECK(r.status == KILN_ERR_INVALID_ARGUMENT && std::strstr(r.reason, "needs 1 skill point(s), 0 available"));
    CHECK(!fs.note.on);  // the refused unlock's note ended with its scope
    // force: no rule, no check, no record (unchanged)
    const int notes = fs.notes;
    CHECK(unlock(0xb, true).status == KILN_OK && fs.notes == notes && fs.recorded == 2);
    teardown_plan();
}

void an_older_skills_table_or_unavailable_cost_hook_uses_the_game_price() {
    plan_fixture();
    use_fake_skills();
    points_total_is(3);
    give_player_a();
    fs.factor = 0.5f;
    fake_skills.header.size = offsetof(KilnSkillsApi, cost_unlock);  // complete pre-32.11 table, no tail member
    CHECK(unlock(0xb).status == KILN_OK && spent_now() == 3);
    CHECK(fs.prices == 0 && fs.notes == 0 && fs.recorded == 0);  // never called the absent member
    fake_skills.header.size = sizeof fake_skills;
    fake_skills.cost_unlock = +[](uint32_t, KilnEntity, uint32_t, void*, int32_t, uint32_t*) -> KilnResult {
        return KILN_ERR_UNAVAILABLE;  // shadow hooks off: the game's own unlock has no rule either
    };
    const auto r = unlock(0xb);
    CHECK(r.status == KILN_ERR_INVALID_ARGUMENT && std::strstr(r.reason, "needs 2 skill point(s), 0 available"));
    CHECK(spent_now() == 3 && fs.recorded == 0);
    teardown_plan();
}

void unlock_with_free_skills_skips_the_cost_check() {
    plan_fixture();
    use_fake_skills();
    points_total_is(1);
    give_player_a();  // 1 of 1 spent
    G.free_skills = +[] { return true; };
    F.free_skills = true;
    const KilnSkillPlanEntry build[] = {{0xa, 1}, {0xb, 2}};
    KilnSkillPlanResult pr{};
    pr.size = sizeof pr;
    uint32_t order[8] = {};
    CHECK(t_plan(1, build, 2, &pr, order, 8) == KILN_OK && pr.problem == KILN_PLAN_OK && pr.steps == 2);
    CHECK(unlock(0xb).status == KILN_OK && unlock(0xb).status == KILN_OK);
    CHECK(spent_now() == 5);  // the levels still count (the game's unlock only skips its check)
    // the flag off (as on every shipped build): checked again
    G.free_skills = +[] { return false; };
    F.free_skills = true;
    CHECK(unlock(0xb).status == KILN_ERR_INVALID_ARGUMENT);
    teardown_plan();
}

// 0.2.0-dev.33.2: KILN_PLAN_F_ASSUME_RESET plans from an empty tree with the player's total points (respec mods: "is this build
// valid after a reset"), whatever the player has now, and never writes the player's own list.
void plan_assume_reset_starts_from_an_empty_tree() {
    plan_fixture();
    points_total_is(6);
    // the player has 0xa and 0xb at level 3: 7 of 6 points spent (over budget, as after a points loss)
    const uint32_t a = 0xa, b = 0xb;
    std::memcpy(plan_unlocked + kU_Known, &a, 4);
    std::memcpy(plan_unlocked + kU_Known + 4, &b, 4);
    plan_unlocked[kU_Levels + 1] = 3 << 5;
    uint8_t before[kUnlockedSize];
    std::memcpy(before, plan_unlocked, sizeof before);
    uint32_t order[8] = {};
    KilnSkillPlanResult r{};
    const auto ask = [&](const KilnSkillPlanEntry* build, uint32_t n, uint32_t flags, uint32_t capacity = 8) {
        std::memset(order, 0, sizeof order);
        r = {};
        r.size = sizeof r;
        r.flags = flags;
        return t_plan(1, build, n, &r, order, capacity);
    };
    // a smaller build than the tree: the default plan says reset first; the empty-tree plan walks it from the root
    const KilnSkillPlanEntry smaller[] = {{0xa, 1}, {0xb, 2}};
    CHECK(ask(smaller, 2, 0) == KILN_OK && r.problem == KILN_PLAN_NEEDS_RESET && r.node == 0xb && r.flags == 0);
    CHECK(ask(smaller, 2, KILN_PLAN_F_ASSUME_RESET) == KILN_OK && r.problem == KILN_PLAN_OK);
    CHECK(r.flags == KILN_PLAN_F_ASSUME_RESET && r.steps == 3 && order[0] == 0xa && order[1] == 0xb && order[2] == 0xb);
    CHECK(r.need == 1 + 2 + 2 && r.have == 6);  // counted from 0, not from the 7 spent now
    // a node whose prerequisite (0xa) is not in the build is not reachable on the empty tree
    const KilnSkillPlanEntry orphan[] = {{0xb, 1}};
    CHECK(ask(orphan, 1, KILN_PLAN_F_ASSUME_RESET) == KILN_OK && r.problem == KILN_PLAN_NOT_CONNECTED && r.node == 0xb);
    // a build that costs more than the player's total
    const KilnSkillPlanEntry dear[] = {{0xa, 1}, {0xb, 3}};
    CHECK(ask(dear, 2, KILN_PLAN_F_ASSUME_RESET) == KILN_OK && r.problem == KILN_PLAN_NOT_ENOUGH_POINTS && r.need == 7 && r.have == 6);
    // the same tree as the player's own: nothing to reset, the default plan is OK with no steps; the empty-tree one plans all of it
    CHECK(ask(dear, 2, 0) == KILN_OK && r.problem == KILN_PLAN_OK && r.steps == 0);
    // no steps and an unreadable spent sum are not needed: only the player's total has to read
    G.points_spent = nullptr;
    F.points_spent = false;
    CHECK(ask(smaller, 2, KILN_PLAN_F_ASSUME_RESET) == KILN_OK && r.problem == KILN_PLAN_OK && r.need == 5 && r.have == 6);
    // a flag this build does not know is ignored and not echoed
    CHECK(ask(smaller, 2, 0x80) == KILN_OK && r.flags == 0);
    // answers about the player are the same as before: not a player, an uninitialised tree
    CHECK(t_plan(2, smaller, 2, &r, order, 8) == KILN_OK && r.problem == KILN_PLAN_NOT_A_PLAYER);
    plan_unlocked[0] = 0;
    CHECK(ask(smaller, 2, KILN_PLAN_F_ASSUME_RESET) == KILN_OK && r.problem == KILN_PLAN_UNAVAILABLE);
    plan_unlocked[0] = 1;
    // the order buffer: too small says how long
    CHECK(ask(smaller, 2, KILN_PLAN_F_ASSUME_RESET, 1) == KILN_ERR_BUFFER_TOO_SMALL && r.steps == 3);
    CHECK(std::memcmp(before, plan_unlocked, sizeof before) == 0);  // the player's own list: untouched
    CHECK(marks == 0);
    teardown_plan();
}

// ---- a request is its character's, and what the game did stays true ----
// A player entity belongs to the player's slot: a leave and another character's join can fall between two steps.
KilnProgressionResult answered;
int answers = 0;
void character(uint32_t handle, uint64_t joined) { entity_1_handle = handle, entity_1_joined = joined; }
void requests_fixture() {
    plan_fixture();
    character(0x40, 10);
    entity_1_here = true;
    s_unlocked = 20, s_tree = 26, s_know = 27;
    iterator[s_unlocked] = reinterpret_cast<uintptr_t>(plan_unlocked), iterator[s_unlocked + 5] = 1;
    iterator[s_tree] = iterator[s_know] = reinterpret_cast<uintptr_t>(&bal_token);
    g_queue.clear(), g_applied.clear();
    for (auto& seen : g_seen) seen = SlotSeen{};
    answered = {}, answers = told = nodes_told = 0;
}
void requests_done() {
    s_unlocked = s_tree = s_know = -1;
    g_queue.clear(), g_applied.clear();
    entity_1_here = true;
    teardown_plan();
}
bool ask(uint32_t op, uint32_t node, uint32_t value = 0) {
    KilnProgressionRequest rq{};
    rq.size = sizeof rq;
    rq.op = op, rq.entity = 1, rq.node = node, rq.value = value;
    rq.callback = +[](const KilnProgressionResult* r, void*) { answered = *r, ++answers; };
    return t_submit(7, &rq, nullptr) == KILN_OK;
}
bool has_node(uint32_t id) { return find_known(plan_unlocked, id) >= 0; }
void a_request_never_reaches_the_next_character() {
    requests_fixture();
    pre(1);
    CHECK(ask(KILN_PROG_OP_UNLOCK, 0xa));
    character(0x80, 2);  // the one who asked left, another one joined in its slot before the next step
    pre(2);
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(!has_node(0xa));
    CHECK(answers == 1 && answered.status == KILN_ERR_NOT_FOUND && !answered.applied && std::strstr(answered.reason, "left before the change"));
    CHECK(answered.after.size == 0 && told == 0);
    // the same player back on the same entity is another stay too
    CHECK(ask(KILN_PROG_OP_UNLOCK, 0xa));
    character(0x80, 3);
    pre(3);
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(answers == 2 && answered.status == KILN_ERR_NOT_FOUND && !has_node(0xa));
    // and who is still there gets it
    CHECK(ask(KILN_PROG_OP_UNLOCK, 0xa));
    pre(4);
    prog_each(nullptr, iterator, 1, nullptr);
    pre(6);
    CHECK(answers == 3 && answered.status == KILN_OK && answered.applied == 1 && answered.after.nodes == 1 && has_node(0xa) && told == 1);
    requests_done();
}
void the_values_after_a_change_are_its_characters() {
    requests_fixture();
    pre(1);
    CHECK(ask(KILN_PROG_OP_UNLOCK, 0xa));
    pre(2);
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(has_node(0xa));
    character(0x80, 3);  // another character before the values after the change were read
    pre(4);
    CHECK(answers == 1 && answered.status == KILN_OK && answered.applied == 1 && std::strstr(answered.reason, "before the values after it were read"));
    CHECK(answered.after.size == 0 && answered.after.flags == 0 && told == 0);
    requests_done();
}
void the_world_closing_keeps_what_the_game_did() {
    requests_fixture();
    pre(1);
    CHECK(ask(KILN_PROG_OP_UNLOCK, 0xa) && ask(KILN_PROG_OP_LOCK, 0xb));
    pre(2);
    prog_each(nullptr, iterator, 1, nullptr);
    CHECK(has_node(0xa) && g_applied.size() == 2);
    CHECK(ask(KILN_PROG_OP_UNLOCK, 0xb));  // never reaches the game
    static std::vector<KilnProgressionResult> all;
    all.clear();
    for (auto* queue : {&g_queue, &g_applied})
        for (Pending& p : *queue) p.req.callback = +[](const KilnProgressionResult* r, void*) { all.push_back(*r); };
    entity_1_here = false;  // kiln.players has ended its session by then
    session_end();
    CHECK(all.size() == 3);
    if (all.size() == 3) {
        CHECK(all[0].status == KILN_OK && all[0].applied == 1 && all[0].after.size == 0 && std::strstr(all[0].reason, "before the values after it were read"));
        CHECK(all[1].status == KILN_ERR_INVALID_ARGUMENT && !all[1].applied && std::strstr(all[1].reason, "not unlocked"));
        CHECK(all[2].status == KILN_ERR_NOT_FOUND && !all[2].applied && std::strstr(all[2].reason, "the world closed"));
        KilnProgressionResult later{};
        CHECK(t_result(all[0].request, &later) == KILN_OK && later.status == KILN_OK && later.applied == 1);
    }
    requests_done();
}
void level_events_compare_one_character_with_itself() {
    requests_fixture();
    pre(1);
    KilnProgression p{};
    p.size = sizeof p, p.entity = 1, p.flags = KILN_PROG_HAS_LEVEL | KILN_PROG_HAS_SKILLS, p.level = 5, p.points_spent = 3, p.nodes = 2;
    observe(p, 0);
    const uint64_t before = g_seq;
    nodes_told = 0;
    character(0x80, 2);
    p.level = 30, p.points_spent = 40, p.nodes = 9;
    observe(p, 0);
    CHECK(g_seq == before && nodes_told == 0);  // another character's values: no change of anyone's
    p.level = 31, p.points_spent = 42, p.nodes = 9;
    observe(p, 0);
    CHECK(g_seq == before + 2 && nodes_told == 1);
    p.nodes = 8;  // a free node locked: the points say nothing
    observe(p, 0);
    CHECK(g_seq == before + 2 && nodes_told == 2);
    requests_done();
}
// Off the tick thread the values are the last sample's: never the last character's for the next one on the entity
void a_snapshot_is_its_characters() {
    requests_fixture();
    pre(1);
    KilnProgression p{}, out{};
    p.size = sizeof p, p.entity = 1, p.flags = KILN_PROG_HAS_LEVEL, p.level = 5;
    observe(p, 0);
    const auto off_thread = [&] {
        api.on_tick_thread = +[] { return false; };
        const KilnResult rc = t_get(1, &out);
        api.on_tick_thread = +[] { return true; };
        return rc;
    };
    CHECK(off_thread() == KILN_OK && out.level == 5 && (out.flags & KILN_PROG_SNAPSHOT));
    character(0x80, 2);
    CHECK(off_thread() == KILN_ERR_NOT_FOUND);
    p.level = 30;
    observe(p, 0);
    CHECK(off_thread() == KILN_OK && out.level == 30);
    requests_done();
}

// ---- KR-HV2G: the game's sums are asked when something changed, not with every sample ----
// Another mod's hooks run inside them: one took every scratch copy of the masks for a new player and wrote a log line each.
struct Calls {
    int spent = 0, total = 0, rebuilt = 0, index = 0;
    bool none() const { return !spent && !total && !rebuilt && !index; }
} calls;
alignas(8) uint8_t sums_ui[kUiSize], sums_tree[0x40], sums_res[8 + 2 * kNodeSize];
alignas(8) uint8_t sums_know[0x10], sums_sys[0x100], sums_data[0x20], sums_rewards[0x60], sums_block[0x90];
alignas(8) uint32_t sums_keys[8];
alignas(8) uint64_t sums_values[8];
int32_t hidden_points = 0;  // a mod's own store, added by its hook on the sum: no byte Kiln can see
uint32_t per_level_now = 2;
bool spent_fails = false;
uint8_t carried_amount = 0;  // reward 2's amount in the game's own copy: kiln.assets carries it over inside the sum (0: nothing to carry)
std::vector<KilnSkillsShadowEntry> shadow_table;
uint64_t cost_records = 0;
decltype(G.ui_rebuild) plain_rebuild = nullptr;
decltype(G.points_spent) plain_spent = nullptr;
template <class T>
void put(uint8_t* at, T v) { std::memcpy(at, &v, sizeof v); }
uint8_t* tree_node(int i) { return sums_res + 8 + static_cast<size_t>(i) * kNodeSize; }
// The game's player_skilltree in the step after a change.
void game_step() {
    if (sums_ui[kUi_Change] == plan_unlocked[kU_Change]) return;  // it looks at the counts alone
    std::memset(sums_ui, 0, sizeof sums_ui);
    plain_rebuild(sums_ui, plan_unlocked, nullptr);
    sums_ui[kUi_Change] = plan_unlocked[kU_Change];
}
void sums_fixture() {
    session_end();  // nothing kept from an earlier test
    plan_fixture();
    character(0x40, 10);
    entity_1_here = true;
    for (auto& seen : g_seen) seen = SlotSeen{};
    hidden_points = 0, per_level_now = 2, spent_fails = false, cost_records = 0, carried_amount = 0;
    shadow_table.clear();
    std::memset(sums_ui, 0, sizeof sums_ui);
    std::memset(sums_tree, 0, sizeof sums_tree);
    put(sums_tree + kTreeResource, reinterpret_cast<uintptr_t>(sums_res));
    put(sums_res, int32_t{8}), put(sums_res + 4, uint32_t{2});
    std::memcpy(tree_node(0), plan_node_a, kNodeSize), std::memcpy(tree_node(1), plan_node_b, kNodeSize);
    g_w.tree = sums_tree, g_w.knowledge = sums_know;
    world_api.component = +[](KilnEntity e, uint32_t hash, uint32_t* n) -> const void* {
        if (e != 1) return nullptr;
        if (hash == H_LEVEL) return *n = kLevelSize, static_cast<const void*>(&level_block);
        if (hash == H_EXPERIENCE) return *n = kExperienceSize, static_cast<const void*>(&exp_block);
        if (hash == H_UNLOCKED) return *n = kUnlockedSize, static_cast<const void*>(plan_unlocked);
        if (hash == H_UI) return *n = kUiSize, static_cast<const void*>(sums_ui);
        return nullptr;
    };
    // the knowledge the game's sum reads: two rewards (id 1 of 1 point, id 2 of 3), none owned
    L.know_system = 8, L.know_single = 0xd2, L.know_blocks = 0x98, L.know_valid = 0x8a, L.know_data = 8, L.know_res = 0x10,
    L.know_points = 0x38, L.know_cap = 0x10, L.know_values = 0x40, L.know_stride = 0x90;
    for (auto* b : {sums_sys, sums_sys + 0x80}) std::memset(b, 0, 0x80);
    std::memset(sums_rewards, 0, sizeof sums_rewards), std::memset(sums_block, 0, sizeof sums_block);
    std::memset(sums_keys, 0, sizeof sums_keys), std::memset(sums_values, 0, sizeof sums_values);
    put(sums_know + 8, reinterpret_cast<uintptr_t>(sums_sys));
    put(sums_sys + 0x98, reinterpret_cast<uintptr_t>(sums_block)), put(sums_sys + 8, reinterpret_cast<uintptr_t>(sums_data));
    put(sums_data + 0x10, reinterpret_cast<uintptr_t>(sums_rewards));
    put(sums_rewards + 0x38, int32_t{0x10}), put(sums_rewards + 0x3c, uint32_t{2});
    put(sums_rewards + 0x48, uint32_t{1}), sums_rewards[0x4c] = 1, put(sums_rewards + 0x50, uint32_t{2}), sums_rewards[0x54] = 3;
    sums_block[0x8a] = 1;
    put(sums_block + 0x10, uint64_t{8});
    put(sums_block + 0x28, reinterpret_cast<uintptr_t>(sums_keys)), put(sums_block + 0x40, reinterpret_cast<uintptr_t>(sums_values));
    g_know = {{1, 1}, {2, 3}};
    g_know_ok = true;
    G.know_index = +[](const void*, const uint32_t* id) -> uint64_t {
        ++calls.index;
        for (uint64_t i = 0; i < 8; ++i)
            if (sums_keys[i] == *id) return i;
        return 8;
    };
    F.know_index = true;
    G.per_level = +[](void*) { return per_level_now; };
    g_balance.initialize({60, 2});
    G.points_total = +[](void* out, void*, void*, uint32_t level, uint32_t) -> void* {
        ++calls.total;
        if (carried_amount) sums_rewards[0x54] = carried_amount;
        uint32_t total = per_level_now * (level - 1);
        const uint8_t* reward_table = sums_rewards + 0x48;
        for (int r = 0; r < 2; ++r)
            for (int i = 0; i < 8; ++i)
                if (sums_keys[i] == reward_table[r * 8] && sums_values[i]) total += reward_table[r * 8 + 4];
        static_cast<uint8_t*>(out)[0] = 0;
        std::memcpy(static_cast<uint8_t*>(out) + 8, &total, 4);
        return out;
    };
    plain_rebuild = G.ui_rebuild;
    G.ui_rebuild = +[](void* ui, const void* unlocked, void* tree) {
        ++calls.rebuilt;
        return plain_rebuild(ui, unlocked, tree);
    };
    plain_spent = +[](const void* masks, const void* levels, void*) -> int32_t {
        uint64_t mask;
        std::memcpy(&mask, masks, 8);
        uint16_t a, b;
        std::memcpy(&a, tree_node(0) + kN_Cost, 2), std::memcpy(&b, tree_node(1) + kN_Cost, 2);
        return (mask & 1 ? a : 0) + (mask & 2 ? b * static_cast<const uint8_t*>(levels)[1] : 0) + hidden_points;
    };
    G.points_spent = +[](const void* masks, const void* levels, void* tree) -> int32_t {
        ++calls.spent;
        return spent_fails ? -1 : plain_spent(masks, levels, tree);
    };
    use_fake_skills();
    fake_skills.shadow_get = +[](uint32_t, KilnEntity, KilnSkillsShadowEntry* out, uint32_t cap, uint32_t* n) -> KilnResult {
        *n = static_cast<uint32_t>(shadow_table.size());
        for (uint32_t i = 0; out && i < *n && i < cap; ++i) out[i] = shadow_table[i];
        return KILN_OK;
    };
    fake_skills.cost_seq = +[]() -> uint64_t { return cost_records; };
    G.points_spent = +[](const void* masks, const void* levels, void* tree) -> int32_t {
        const int32_t game = game_points_spent(masks, levels, tree);
        if (game < 0 || !fs.scope) return game;
        return game + 5 * static_cast<int32_t>(shadow_table.size()) - fs.recorded;  // kiln.skills' own hook on the sum
    };
}
void sums_done() {
    session_end();
    g_know.clear(), g_know_ok = false;
    G.know_index = nullptr, F.know_index = false;
    fake_skills.cost_seq = nullptr;
    shadow_table.clear();
    L = Layout{};
    requests_done();
}
std::vector<KilnProgressionEvent> events_since(uint64_t seq) {
    std::vector<KilnProgressionEvent> v(16);
    uint32_t n = 0;
    t_events(seq, v.data(), 16, &n);
    v.resize(n);
    return v;
}
void the_games_sums_run_only_when_something_changed() {
    sums_fixture();
    uint64_t step = 0, seq = 0;
    const auto sample = [&] {
        calls = {};
        seq = g_seq;
        pre(step += 8);
    };
    const auto only = [&](uint32_t kind, uint32_t was, uint32_t is) {
        const auto ev = events_since(seq);
        return ev.size() == 1 && ev[0].kind == kind && ev[0].entity == 1 && ev[0].old_value == was && ev[0].new_value == is;
    };
    const auto quiet = [&] { return g_seq == seq; };
    sample();
    // the game's own masks are in step: its sum runs on them, and no scratch copy is made
    CHECK(calls.spent == 1 && calls.total == 1 && calls.rebuilt == 0 && quiet());
    CHECK(g_snap[1].points_spent == 0 && g_snap[1].points_total == 98 && g_snap[1].points_givable == 4 && g_snap[1].level == 50);

    int asked = 0;
    for (int i = 0; i < 20; ++i) {
        sample();
        asked += !calls.none();
    }
    CHECK(asked == 0 && quiet());
    CHECK(g_snap[1].step == step && (g_snap[1].flags & KILN_PROG_HAS_POINTS) && g_snap[1].points_available == 98 && g_snap[1].points_givable == 4);

    // a learned skill
    const uint32_t a = 0xa, b = 0xb;
    std::memcpy(plan_unlocked + kU_Known, &a, 4), ++plan_unlocked[kU_Change];
    game_step();
    sample();
    CHECK(calls.spent == 1 && calls.total == 0 && calls.rebuilt == 0 && calls.index == 0 && only(KILN_PROG_EVENT_SKILLS, 0, 1));
    CHECK(g_snap[1].nodes == 1 && g_snap[1].points_available == 97);
    // a level
    level_block.level = 51, level_block.maximum = 60;
    sample();
    CHECK(calls.spent == 0 && calls.total == 1 && calls.rebuilt == 0 && only(KILN_PROG_EVENT_LEVEL, 50, 51) && g_snap[1].points_total == 100);
    // experience alone asks nothing of the sums and shows at once
    exp_block.earned += 5;
    sample();
    CHECK(calls.none() && quiet() && g_snap[1].experience == exp_block.earned);
    // a reward owned now
    sums_keys[3] = 2, sums_values[3] = 1;
    sample();
    CHECK(calls.spent == 0 && calls.total == 1 && quiet() && g_snap[1].points_total == 103 && g_snap[1].points_givable == 1);
    // another mod changes the rewards, then a price, in the game's memory
    sums_rewards[0x54] = 4;
    sample();
    CHECK(calls.spent == 0 && calls.total == 1 && g_snap[1].points_total == 104);
    put(tree_node(0) + kN_Cost, uint16_t{2});
    sample();
    CHECK(calls.spent == 1 && calls.total == 0 && calls.rebuilt == 0 && only(KILN_PROG_EVENT_SKILLS, 1, 2));
    // the points per level
    per_level_now = 3;
    sample();
    CHECK(calls.spent == 0 && calls.total == 1 && g_snap[1].points_total == 154 && g_snap[1].points_per_level == 3);
    // kiln.skills: a node past the game's caps, then a cost record
    shadow_table.push_back({0xc, 1, {}});
    sample();
    CHECK(calls.spent == 1 && calls.total == 0 && only(KILN_PROG_EVENT_SKILLS, 2, 7) && g_snap[1].nodes == 2);
    fs.recorded = 1, ++cost_records;
    sample();
    CHECK(calls.spent == 1 && calls.total == 0 && only(KILN_PROG_EVENT_SKILLS, 7, 6));
    sample();
    CHECK(calls.none() && quiet());

    // the list is ahead of the game's masks: masks rebuilt as before, right at once, no second event when the game follows
    std::memcpy(plan_unlocked + kU_Known + 4, &b, 4), plan_unlocked[kU_Levels + 1] = 0x20, ++plan_unlocked[kU_Change];
    sample();
    CHECK(calls.rebuilt == 1 && calls.spent == 1 && only(KILN_PROG_EVENT_SKILLS, 6, 8));
    game_step();
    sample();
    CHECK(calls.rebuilt == 0 && calls.spent == 1 && quiet() && g_snap[1].points_spent == 8);
    sample();
    CHECK(calls.none());

    // a mod's own store behind its hook: nothing Kiln can see changed, and it still shows within 320 steps, once
    hidden_points = 10;
    const uint64_t from = step;
    const uint64_t before = g_seq;
    int asks = 0;
    while (g_seq == before && step < from + 1000) sample(), asks += calls.spent;
    CHECK(step - from <= 320 && asks == 1 && calls.rebuilt == 0 && only(KILN_PROG_EVENT_SKILLS, 8, 18));
    // ... and from then on once in 320 steps
    asks = 0;
    int totals = 0;
    for (int i = 0; i < 400; ++i) sample(), asks += calls.spent, totals += calls.total;
    CHECK(asks == 10 && totals == 10);

    // a price written now: the sample tells it
    put(tree_node(0) + kN_Cost, uint16_t{1});
    sample();
    CHECK(calls.spent == 1 && calls.total == 0 && only(KILN_PROG_EVENT_SKILLS, 18, 17));

    // the nodes' running effects and the version of the client's last request move without a skill changing
    plan_unlocked[0x404] ^= 1, plan_unlocked[kU_Version] ^= 1;
    sample();
    CHECK(calls.none() && quiet());

    // a sum that fails: no answer, asked again after a change or with the slow re-read, not with every sample
    hidden_points = 0, put(tree_node(0) + kN_Cost, uint16_t{2}), spent_fails = true;
    sample();
    CHECK(calls.spent == 1 && quiet() && !(g_snap[1].flags & KILN_PROG_HAS_SKILLS));
    sample();
    CHECK(calls.none() && quiet() && !(g_snap[1].flags & KILN_PROG_HAS_SKILLS));
    spent_fails = false;
    const uint64_t failed_at = step;
    for (asks = 0; g_seq == seq && step < failed_at + 1000;) sample(), asks += calls.spent;
    CHECK(step - failed_at <= 320 && asks == 1 && only(KILN_PROG_EVENT_SKILLS, 17, 8));

    // the next character on the entity never gets the last one's answers, even with the same bytes
    character(0x80, 99);
    hidden_points = 3;
    sample();
    CHECK(calls.spent == 1 && calls.total == 1 && quiet() && g_snap[1].points_spent == 11);
    hidden_points = 0;
    // ... nor does the next world: the same character, the same bytes, and steps that begin again
    sums_fixture();
    step = 0;
    sample();
    CHECK(calls.spent == 1 && g_snap[1].points_spent == 0);
    sums_fixture();
    hidden_points = 7;
    sample();
    CHECK(calls.spent == 1 && calls.total == 1 && quiet() && g_snap[1].points_spent == 7);
    sums_done();
}

// What a mod reads back in the step in which it changed something is the game's answer now, whichever way it changed it, as
// before the answers were kept. And only a list the game's masks do not follow is counted on a copy.
void a_read_somebody_asks_for_is_the_games_answer_now() {
    sums_fixture();
    uint64_t step = 0, seq = 0;
    const auto sample = [&] {
        calls = {};
        seq = g_seq;
        pre(step += 8);
    };
    const auto only = [&](uint32_t was, uint32_t is) {
        const auto ev = events_since(seq);
        return ev.size() == 1 && ev[0].kind == KILN_PROG_EVENT_SKILLS && ev[0].old_value == was && ev[0].new_value == is;
    };
    KilnProgression got{};
    const auto get = [&] {
        calls = {};
        return t_get(1, &got) == KILN_OK && (got.flags & KILN_PROG_HAS_POINTS) && (got.flags & KILN_PROG_HAS_SKILLS);
    };
    const uint32_t a = 0xa, b = 0xb;
    std::memcpy(plan_unlocked + kU_Known, &a, 4), ++plan_unlocked[kU_Change];
    game_step();
    sample();
    CHECK(get() && got.points_spent == 1 && got.points_total == 98 && calls.rebuilt == 0);
    // points a mod adds in its own hook on the sum
    hidden_points = 4;
    CHECK(get() && got.points_spent == 5 && calls.rebuilt == 0);
    sample();
    CHECK(calls.none() && only(1, 5));  // and who reads makes the next sample tell it, not the slow re-read
    // a reward amount another mod wrote into the game's own copy: carried over inside the sum
    sums_keys[3] = 2, sums_values[3] = 1;
    CHECK(get() && got.points_total == 101);
    carried_amount = 9;
    CHECK(get() && got.points_total == 107);
    // points per level written into the game's table: Kiln's own copy follows with the next step
    per_level_now = 3;
    CHECK(get() && got.points_total == 156);
    sample();
    CHECK(g_snap[1].points_total == 156 && g_snap[1].points_per_level == 3);
    // a price
    put(tree_node(0) + kN_Cost, uint16_t{3});
    CHECK(get() && got.points_spent == 7);
    sample();
    CHECK(only(5, 7));

    // a node put into the list with its count left alone: the game keeps its old masks, Kiln counts the list
    std::memcpy(plan_unlocked + kU_Known + 4, &b, 4), plan_unlocked[kU_Levels + 1] = 0x20;
    game_step();
    CHECK(sums_ui[0] == 1);
    CHECK(get() && got.points_spent == 9 && got.nodes == 2 && calls.rebuilt == 1);
    sample();
    CHECK(calls.none() && only(7, 9));
    // the game follows once the count moves: its own masks again
    ++plan_unlocked[kU_Change];
    game_step();
    CHECK(get() && got.points_spent == 9 && got.nodes == 2 && calls.rebuilt == 0 && calls.spent == 1);
    sample();
    CHECK(calls.none() && g_seq == seq);
    // the sample alone sees such an edit too
    plan_unlocked[kU_Levels + 1] = 0x40;
    sample();
    CHECK(calls.spent == 1 && calls.rebuilt == 1 && only(9, 11));
    plan_unlocked[kU_Levels + 1] = 0x20;  // taken back: list and masks agree again
    sample();
    CHECK(calls.spent == 1 && calls.rebuilt == 0 && only(11, 9));
    // an unlearn taken back puts the node into another slot: the same list
    std::memset(plan_unlocked + kU_Known + 4, 0, 4), plan_unlocked[kU_Levels + 1] = 0;
    std::memcpy(plan_unlocked + kU_Known + 28, &b, 4), plan_unlocked[kU_Levels + 7] = 0x20;
    sample();
    CHECK(calls.none() && g_seq == seq);
    // the game derives its masks after an action it did, whatever the count says (docs/re/progression.md section 3): current
    plan_unlocked[kU_Levels + 7] = 0x40;
    sums_ui[kUi_Change] = static_cast<uint8_t>(plan_unlocked[kU_Change] + 1);
    game_step();
    sample();
    CHECK(calls.spent == 1 && calls.rebuilt == 0 && only(9, 11));

    // a node the tree does not know: the rebuild says no, once, not with every sample
    static bool unknown;
    unknown = true;
    G.ui_rebuild = +[](void* ui, const void* unlocked, void* tree) { return ++calls.rebuilt, !unknown && plain_rebuild(ui, unlocked, tree); };
    ++plan_unlocked[kU_Change];
    sample();
    CHECK(calls.rebuilt == 1 && calls.spent == 0 && !(g_snap[1].flags & KILN_PROG_HAS_SKILLS) && (g_snap[1].flags & KILN_PROG_HAS_POINTS));
    int copies = 0;
    for (int i = 0; i < 80; ++i) sample(), copies += calls.rebuilt;
    CHECK(copies == 2);  // 640 steps: the slow re-read only
    unknown = false;
    CHECK(get() && got.points_spent == 11);  // asked for: tried again at once

    // the masks' component goes away under the player (another archetype), then the list too
    static bool ui_here, list_here;
    ui_here = false, list_here = true;
    world_api.component = +[](KilnEntity e, uint32_t hash, uint32_t* n) -> const void* {
        if (e != 1) return nullptr;
        if (hash == H_LEVEL) return *n = kLevelSize, static_cast<const void*>(&level_block);
        if (hash == H_EXPERIENCE) return *n = kExperienceSize, static_cast<const void*>(&exp_block);
        if (hash == H_UNLOCKED && list_here) return *n = kUnlockedSize, static_cast<const void*>(plan_unlocked);
        if (hash == H_UI && ui_here) return *n = kUiSize, static_cast<const void*>(sums_ui);
        return nullptr;
    };
    sample();
    CHECK(calls.rebuilt == 1 && g_snap[1].points_spent == 11);
    list_here = false;
    sample();
    CHECK(calls.spent == 0 && calls.rebuilt == 0 && !(g_snap[1].flags & KILN_PROG_HAS_SKILLS));
    // the player leaves: nothing of theirs is asked any more
    entity_1_here = false;
    sample();
    CHECK(calls.none() && g_snap[1].size == 0);
    entity_1_here = true;
    sums_done();
}
}  // namespace
// A2 C1: the level and skill paths are gated by players' own features, as on the base (players.progression with
// players/AttrRecompute, players.skills with players/SkillUiRebuild and SkillTreeConnected). Another service's
// capability held or off (items.gear, skills.functions) leaves them on; players' own hold still turns its path off.
void own_capabilities_gate_level_and_skills() {
    const auto start = [](std::vector<std::string> held) {
        reset_runtime();
        G.node_by_id = +[](uint32_t, void*) -> uint8_t* { return nullptr; };
        G.ui_rebuild = +[](void*, const void*, void*) { return true; };
        G.reachable = +[](uint32_t, const void*, void*) { return true; };
        G.node_set = +[](uint32_t, void*, bool, void*) { return true; };
        G.connected = +[](const void*, void*) { return true; };
        G.points_spent = +[](const void*, const void*, void*) { return int32_t{0}; };
        G.points_total = +[](void* out, void*, void*, uint32_t, uint32_t) { return out; };
        api.feature = +[](KilnStr name) {
            const std::string_view n(name.ptr, name.len);
            return n == "players.progression" || n == "players.skills";
        };
        api.constant = +[](KilnStr, int64_t* out) -> KilnResult {
            *out = 8;
            return KILN_OK;
        };
        api.service = +[](KilnStr name, uint32_t) -> const void* {
            return std::string_view(name.ptr, name.len) == KILN_GATE_FUNCTIONS_SERVICE ? &gf_api : nullptr;
        };
        api.register_service = +[](KilnOwner, KilnStr, const void*) -> KilnResult { return KILN_OK; };
        gf_held = std::move(held);
        g_level_ok = g_skills_ok = false;
        kiln::progression::main(&api, 0);
    };
    start({});
    CHECK(g_level_ok && g_skills_ok);
    start({"items.gear", "skills.functions"});
    CHECK(g_level_ok && g_skills_ok);
    start({"players.progression"});
    CHECK(!g_level_ok && !g_skills_ok);
    start({"players.skills"});
    CHECK(g_level_ok && !g_skills_ok);
    g_knowledge_hook.reset();
    gf_held.clear();
}
int runtime_tests() {
    own_capabilities_gate_level_and_skills();
    widening_layout_does_not_need_grant_or_singleton_wrapper();
    external_per_level_change_refreshes_readout();
    wide_sum_reads_effective_resource();
    changed_rewards_grant_points_not_flags();
    late_batch_logs_fallback();
    fault_after_an_earlier_slice_keeps_the_revision(KILN_WRAP_FAULT);
    fault_after_an_earlier_slice_keeps_the_revision(KILN_WRAP_BUDGET);
    production_wrap_and_program_do_not_both_refresh();
    refused_and_pending_stages_use_the_program();
    plan_runtime_reads_a_copy();
    unlock_without_a_rule_is_the_game_price();
    unlock_under_a_factor_pays_the_rule_price();
    an_older_skills_table_or_unavailable_cost_hook_uses_the_game_price();
    unlock_with_free_skills_skips_the_cost_check();
    plan_assume_reset_starts_from_an_empty_tree();
    a_request_never_reaches_the_next_character();
    the_values_after_a_change_are_its_characters();
    the_world_closing_keeps_what_the_game_did();
    level_events_compare_one_character_with_itself();
    a_snapshot_is_its_characters();
    the_games_sums_run_only_when_something_changed();
    a_read_somebody_asks_for_is_the_games_answer_now();
    g_knowledge_hook.reset();
    std::printf("progression_refresh_runtime_test: %d PASS, %d FAIL\n", pass, fail);
    return fail ? 1 : 0;
}
}  // namespace kiln::progression
int main() { return kiln::progression::runtime_tests(); }
