// SPDX-License-Identifier: MIT
#include "../summon_staff.cpp"

#include <array>
#include <cassert>
#include <cstdio>
#include <cstring>

using namespace kiln::survivors;
namespace gf = kiln::gate::functions;
namespace kiln::knowledge {
uint32_t selected;
bool catalog_has_summon_tool(uint32_t npc, uint32_t item) { return npc == selected && item == 53; }
bool copy_guarded(void* dst, const void* src, size_t n) {
    if (!src) return false;
    std::memcpy(dst, src, n);
    return true;
}
}
namespace {
int calls, accepted;
std::array<uint8_t, 224> world;
uintptr_t storage;
bool in_game = true;
bool null_entity_ptr = false;
bool on_tick = true;
bool throw_on_call = false;
uint8_t verdict = 1;

uint8_t KILN_CALL deny(const KilnSurvivorStaff* s, uint8_t after) {
    assert(s->size == sizeof *s && s->player == 704 && s->npc_id);
    if (s->bed) assert(s->bed == 501 && !after);
    ++calls;
    accepted += after;
    if (throw_on_call) throw 1;
    return verdict;
}

void test_ready_and_reasons(const staff::Layout& layout) {
    struct ReadyEnv {
        bool feat_staff = true, feat_know = true, feat_npc = true;
        bool res_spawn = true, res_bed = true, res_job = true, res_ent = true;
        bool const_ok = true;
        uint8_t ks_know = 1, ks_npc = 1;
        int fail_sub_at = 0;  // 1=before, 2=after, 3=bed
        int subs = 0, unsubs = 0;
        uint64_t next_h = 1;
    };
    static ReadyEnv* E = nullptr;
    ReadyEnv env;
    E = &env;

    KilnGateFunctionsApi gate{};
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.info = [](uint32_t id, KilnGameFuncInfo* out) -> KilnResult {
        *out = KilnGameFuncInfo{};
        out->size = sizeof *out;
        if (id == staff::spawn::kStableId) out->address = E->res_spawn ? 0x1000 : 0;
        else if (id == gf::items::jobStorage::kStableId) out->address = E->res_job ? 0x2000 : 0;
        else if (id == gf::world::currentEntityId::kStableId) out->address = E->res_ent ? 0x3000 : 0;
        else return KILN_ERR_NOT_FOUND;
        out->state = out->address ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
        return KILN_OK;
    };
    gate.tap_info = [](uint32_t id, uint32_t idx, KilnGameFuncTapInfo* out) -> KilnResult {
        if (id != gf::quests::assignNpc::kStableId || idx != staff::bed::kTapIndex) return KILN_ERR_NOT_FOUND;
        *out = KilnGameFuncTapInfo{};
        out->size = sizeof *out;
        out->address = E->res_bed ? 0x4000 : 0;
        out->state = out->address ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
        return KILN_OK;
    };
    gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn, void*, KilnHandle* out) -> KilnResult {
        assert((d->flags & KILN_GF_SUB_CHECKED) != 0);
        const int n = E->subs + 1;
        if (E->fail_sub_at == n) return KILN_ERR_UNAVAILABLE;
        E->subs = n;
        *out = E->next_h++;
        return KILN_OK;
    };
    gate.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn, void*, KilnHandle* out) -> KilnResult {
        assert((d->flags & KILN_GF_SUB_CHECKED) != 0);
        const int n = E->subs + 1;
        if (E->fail_sub_at == n) return KILN_ERR_UNAVAILABLE;
        E->subs = n;
        *out = E->next_h++;
        return KILN_OK;
    };
    gate.unsubscribe = [](KilnHandle) -> KilnResult {
        ++E->unsubs;
        return KILN_OK;
    };
    gf::bind(&gate);

    KilnApi api{};
    api.server_world = []() { return reinterpret_cast<uintptr_t>(world.data()); };
    api.on_tick_thread = []() { return on_tick; };
    api.feature = [](KilnStr s) -> bool {
        const std::string_view v(s.ptr, s.len);
        if (v == "survivors.staff") return E->feat_staff;
        if (v == "quests.knowledge") return E->feat_know;
        if (v == "quests.npc") return E->feat_npc;
        return false;
    };
    static staff::Layout L;
    L = layout;
    api.constant = [](KilnStr s, int64_t* out) -> KilnResult {
        if (!E->const_ok) return KILN_ERR_NOT_FOUND;
        const std::string_view v(s.ptr, s.len);
        if (v == "survivors/staff.guid") *out = L.guid;
        else if (v == "survivors/staff.position") *out = L.position;
        else if (v == "spawn/actor_params.used_item") *out = L.item;
        else if (v == "world.storage") *out = L.world_storage;
        else if (v == "storage.kind") *out = L.kind;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    KilnPlayersApi players{};
    players.get = [](KilnEntity, KilnPlayer*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    KilnKnowledgeApi knowledge{};
    knowledge.status = [](KilnKnowledgeStatus* ks) -> KilnResult {
        ks->knowledge = E->ks_know;
        ks->npc = E->ks_npc;
        return KILN_OK;
    };

    staff::g_ready = false;
    staff::g_dispatch.store(nullptr);
    assert(staff::set_dispatcher(deny) == KILN_ERR_UNAVAILABLE);

    // Missing services report SERVICE_MISSING.
    assert(!staff::ready(&api, 1, nullptr, &knowledge) && staff::reason() == KILN_CAP_REASON_SERVICE_MISSING);
    assert(!staff::ready(&api, 1, &players, nullptr) && staff::reason() == KILN_CAP_REASON_SERVICE_MISSING);

    // Missing sigdb feature, symbol or constant reports SYMBOL_MISSING.
    env.feat_staff = false;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_SYMBOL_MISSING);
    env.feat_staff = true;
    env.feat_know = false;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_SYMBOL_MISSING);
    env.feat_know = true;
    env.res_bed = false;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_SYMBOL_MISSING);
    env.res_bed = true;
    env.const_ok = false;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_SYMBOL_MISSING);
    env.const_ok = true;

    // Knowledge roster unavailable reports FAULTED and installs no hooks.
    env.ks_npc = 0;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_FAULTED && env.subs == 0);
    env.ks_npc = 1;
    env.ks_know = 0;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_FAULTED && env.subs == 0);
    env.ks_know = 1;

    // Partial hook failure rolls back the earlier subscriptions cleanly.
    env.fail_sub_at = 3;
    assert(!staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_FAULTED);
    assert(env.subs == 2 && env.unsubs == 2 && !staff::g_ready);
    assert(staff::set_dispatcher(deny) == KILN_ERR_UNAVAILABLE);

    // Full install succeeds; a second ready() is idempotent (no duplicate subscriptions).
    env.fail_sub_at = 0;
    env.subs = env.unsubs = 0;
    assert(staff::ready(&api, 1, &players, &knowledge) && staff::reason() == KILN_CAP_REASON_NONE);
    assert(env.subs == 3 && env.unsubs == 0);
    assert(staff::ready(&api, 1, &players, &knowledge) && env.subs == 3);

    // set_dispatcher enforces the tick thread.
    on_tick = false;
    assert(staff::set_dispatcher(deny) == KILN_ERR_WRONG_THREAD);
    on_tick = true;
    assert(staff::set_dispatcher(deny) == KILN_OK);
    assert(staff::set_dispatcher(nullptr) == KILN_OK);

    staff::g_ready = false;
    gf::bind(nullptr);
    E = nullptr;
}

// Drive both production callbacks with generated frames. Model the game's no-match bed
// branch and the actor builder's success byte, including the hosted prediction world.
void apply(uintptr_t params, uint32_t npc, const staff::Layout& layout) {
    calls = accepted = 0;
    null_entity_ptr = false;
    throw_on_call = false;
    verdict = 1;
    KilnGateFunctionsApi gate{};
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* f) -> KilnResult {
        if (id == gf::items::jobStorage::kStableId) f->rax = storage;
        else if (id == gf::world::currentEntityId::kStableId) {
            if (null_entity_ptr) {
                f->rax = 0;
            } else {
                *reinterpret_cast<uint32_t*>(f->gpr[1]) = 704;
                f->rax = f->gpr[1];
            }
        } else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    gf::bind(&gate);
    KilnApi api{};
    api.server_world = []() { return reinterpret_cast<uintptr_t>(world.data()); };
    api.on_tick_thread = []() { return true; };
    KilnPlayersApi players{};
    players.get = [](KilnEntity id, KilnPlayer* p) -> KilnResult {
        if (!in_game) return KILN_ERR_NOT_FOUND;
        p->entity = id;
        p->state = KILN_PLAYER_IN_GAME;
        return KILN_OK;
    };
    staff::g_api = &api;
    staff::g_players = &players;
    staff::g_layout = layout;
    staff::g_ready = true;
    kiln::knowledge::selected = npc;
    assert(staff::set_dispatcher(deny) == KILN_OK);
    void* job = world.data();
    storage = api.server_world() + layout.world_storage;
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(&job);
    frame.gpr[1] = params;
    KilnGameFuncCall call{};
    call.frame = &frame;
    frame.rax = 1;
    staff::spawn::BeforeEvent before(&call);
    staff::before_place(before);
    assert(before.cancelled() && frame.rax == 0 && calls == 1);
    // Already-cancelled before event does not dispatch a second time.
    staff::before_place(before);
    assert(calls == 1);
    staff::spawn::AfterEvent after(&call);
    staff::after_place(after);
    assert(!accepted);
    call.flags = 0;
    staff::after_place(after);
    assert(!accepted); // original returned failure
    frame.rax = 1;
    staff::after_place(after);
    assert(accepted == 1);
    call.flags = KILN_GF_CALL_UNWINDING;
    staff::after_place(after);
    assert(accepted == 1);
    call.flags = 0;
    auto assign = [&](uint32_t bed_id = 501, uint32_t npc_id = 0) {
        KilnRegisters r{};
        r.r13 = frame.gpr[0];
        r.rdi = bed_id;
        r.rax = npc_id ? npc_id : npc;
        staff::bed::ModifyEvent e(&r, 0);
        staff::before_bed(e);
        e.flush_(&r);
        return r.rax;
    };
    assert(assign() == 0 && calls == 3);
    // Bed 0 or npc 0 does not dispatch.
    assert(assign(0, npc) == npc && calls == 3);
    {
        KilnRegisters r{};
        r.r13 = frame.gpr[0];
        r.rdi = 501;
        r.rax = 0;
        staff::bed::ModifyEvent e(&r, 0);
        staff::before_bed(e);
        e.flush_(&r);
        assert(r.rax == 0 && calls == 3);
    }
    // Allowed bed assignment keeps npcId unchanged.
    verdict = 0;
    assert(assign() == npc && calls == 4);
    // Callback exception is caught by guarded() and never vetoes.
    throw_on_call = true;
    assert(assign() == npc && calls == 5);
    staff::before_place(before);
    assert(!before.cancelled() && calls == 6);
    throw_on_call = false;
    verdict = 1;
    // Null ctx and null currentEntityId result fail closed without crashing.
    frame.gpr[0] = 0;
    assert(assign() == npc && calls == 6);
    {
        staff::spawn::BeforeEvent null_before(&call);
        staff::before_place(null_before);
        assert(!null_before.cancelled() && calls == 6);
    }
    frame.gpr[0] = reinterpret_cast<uintptr_t>(&job);
    null_entity_ptr = true;
    assert(assign() == npc && calls == 6);
    staff::before_place(before);
    assert(!before.cancelled() && calls == 6);
    null_entity_ptr = false;

    in_game = false;
    assert(assign() == npc);
    staff::before_place(before);
    in_game = true;
    ++storage;
    assert(assign() == npc);
    staff::before_place(before);
    --storage;
    world[layout.world_storage + layout.kind] = 1;
    assert(assign() == npc);
    staff::before_place(before);
    world[layout.world_storage + layout.kind] = 0;
    assert(staff::set_dispatcher(nullptr) == KILN_OK);
    assert(assign() == npc);
    staff::before_place(before);
    assert(calls == 6 && !before.cancelled());
    staff::g_ready = false;
    gf::bind(nullptr);
}
}

int main() {
    const staff::Layout l{8, 24, 152, 192, 4};
    assert(staff::qualified(l));
    assert(!staff::qualified({}));
    assert(!staff::qualified({8, 20, 152, 192, 4}));
    assert(staff::authority(l, 1000, 1192, 0));
    assert(!staff::authority(l, 0, 192, 0));
    assert(!staff::authority(l, 1000, 1192, 1));
    assert(!staff::authority(l, 1000, 1193, 0));
    assert(!staff::authority(l, UINTPTR_MAX - 50, 141, 0));
    std::array<uint8_t, 240> params{};
    params[8] = 71;
    const auto id = npc_id_of(params.data() + 8);
    const int64_t pos[] = {-3LL * (1LL << 31), 1LL << 32, 13LL << 30};
    std::memcpy(params.data() + 24, pos, sizeof pos);
    params[152] = 53;
    const uintptr_t base = reinterpret_cast<uintptr_t>(params.data());
    size_t readable = params.size();
    auto read = [&](uintptr_t at, void* dst, size_t n) {
        if (at < base || at - base > readable || n > readable - (at - base)) return false;
        std::memcpy(dst, params.data() + (at - base), n);
        return true;
    };
    auto match = [&](uint32_t npc, uint32_t tool) { return npc == id && tool == 53; };
    KilnSurvivorStaff s{};
    auto decode = [&]() { return staff::placement(l, base, read, match, &s); };
    assert(decode());
    assert(!s.bed && s.npc_id == id && s.position.x == -1.5 && s.position.y == 1 && s.position.z == 3.25);
    assert(!staff::placement(l, base, read, match, nullptr));
    test_ready_and_reasons(l);
    apply(base, id, l);
    calls = accepted = 0;
    assert(!staff::refused(s, false, deny));  // no player
    s.player = 704;
    assert(!staff::refused(s, false, nullptr));
    assert(staff::refused(s, false, deny) && calls == 1 && !accepted);
    assert(!staff::refused(s, true, deny) && calls == 2 && accepted == 1);
    s.bed = 501;
    assert(staff::refused(s, false, deny) && calls == 3);
    s.npc_id = 0;
    assert(!staff::refused(s, false, deny) && calls == 3);
    readable = 155;
    assert(!decode());
    readable = params.size();
    params[8] = 17;                    // same action's unrelated VFX template
    assert(!decode());
    params[8] = 0;
    assert(!decode());
    params[8] = 71;
    params[152] = 44;                  // different tool for the same NPC
    assert(!decode());
    params[152] = 0;
    assert(!decode());
    assert(!staff::placement(l, 0, read, match, &s));
    assert(!staff::placement(l, UINTPTR_MAX - 4, read, match, &s));
    std::puts("summon_staff_test: all passed");
}
