// SPDX-License-Identifier: MIT
// kiln.survivors' request handling (survivors.cpp) on the host, with fake services: kiln.knowledge, kiln.items, kiln.world
// (entities, components, the bed program's writes), kiln.spawn, kiln.players, kiln.gameplay and kiln.build, a stepped clock
// and the world's Pre / bed program / Post per step. Review findings S1 (a recruit never reports "nothing written" while its
// grant can still land), S2 (one bed request at a time until its readback) and S3 (the bed program checks the relation at
// the write).
#include "../survivors.cpp"
#include "../summon_staff.cpp"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <map>
#include <thread>
#include <unistd.h>

using namespace kiln::survivors;

namespace kiln::knowledge {
bool catalog_has_summon_tool(uint32_t, uint32_t) { return false; }
bool copy_guarded(void* dst, const void* src, size_t n) {
    if (!src) return false;
    std::memcpy(dst, src, n);
    return true;
}
}

namespace {
int g_fail = 0, g_pass = 0;
void check(bool ok, const std::string& what) {
    if (ok) ++g_pass;
    else { ++g_fail; std::printf("FAIL %s\n", what.c_str()); }
}

// ---- the fake world
uint64_t t_ms = 1000, t_step = 1;
struct Npc { uint8_t guid[16]; std::vector<uint8_t> common = std::vector<uint8_t>(1688), saved = std::vector<uint8_t>(48); KilnVec3 pos; };
std::map<KilnEntity, Npc> npcs;
std::map<KilnEntity, uint32_t> beds;  // bed entity -> associatedNpc
std::map<KilnEntity, KilnVec3> where;
struct Entry { KilnKnowledgeNpc npc; std::string name; uint8_t guid[16]; };
std::vector<Entry> roster;
// summon stubs
const KilnEntity kAltar = 4000;
const uint8_t kBaseGuid[16] = {0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x01};
uint8_t base_comp[48]{};
KilnEntity next_spawn_entity = 2100;
bool use_spawn_pos_override = false;
KilnVec3 spawn_pos_override{};
bool use_spawn_home_override = false;
KilnVec3 spawn_home_override{};
int reset_calls = 0;
bool ignore_reset = false;
void set_home(Npc& n, const KilnVec3& h) {
    float f[3] = {static_cast<float>(h.x), static_cast<float>(h.y), static_cast<float>(h.z)};
    std::memcpy(n.saved.data(), f, 12);
}
// knowledge
uint64_t next_know = 1;
std::map<uint64_t, KilnKnowledgeResult> know_results;  // what result() answers (absent: NOT_FOUND)
std::vector<uint64_t> granted;
const uint32_t kCommon = 11, kBed = 12, kSaved = 13, kBase = 14, kTpl = 15;

uint32_t npc_of_guid(const uint8_t g[16]) { return npc_id_of(g); }
uint32_t& bed_field(KilnEntity npc) { return *reinterpret_cast<uint32_t*>(npcs[npc].common.data() + 0x48); }

KilnResult KILN_CALL k_status(KilnKnowledgeStatus* s) {
    *s = KilnKnowledgeStatus{};
    s->size = sizeof *s;
    s->knowledge = s->npc = s->changes = 1;
    s->applying = 1;
    return KILN_OK;
}
uint32_t KILN_CALL k_count(uint32_t) { return static_cast<uint32_t>(roster.size()); }
KilnResult KILN_CALL k_npc(uint32_t i, KilnKnowledgeNpc* out, char* name, size_t cap, size_t* len) {
    if (i >= roster.size()) return KILN_ERR_NOT_FOUND;
    *out = roster[i].npc;
    const size_t n = std::min(cap - 1, roster[i].name.size());
    std::memcpy(name, roster[i].name.data(), n);
    name[n] = 0;
    *len = n;
    return KILN_OK;
}
KilnResult KILN_CALL k_grant(KilnOwner, KilnEntity, uint32_t, uint32_t, uint64_t* req) {
    *req = next_know++;
    granted.push_back(*req);
    return KILN_OK;
}
KilnResult KILN_CALL k_result(uint64_t id, KilnKnowledgeResult* out) {
    auto it = know_results.find(id);
    if (it == know_results.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
KilnKnowledgeApi K_{};

// world
uint32_t KILN_CALL w_hash(KilnStr n) {
    const std::string s(n.ptr, n.len);
    return s == "NpcCommon" ? kCommon : s == "NpcBed" ? kBed : s == "ActiveNpcStateSaved" ? kSaved : s == "BaseIdComponent" ? kBase : kTpl;
}
const void* KILN_CALL w_component(KilnEntity e, uint32_t h, uint32_t* size) {
    if (h == kCommon && npcs.count(e)) return *size = 1688, npcs[e].common.data();
    if (h == kSaved && npcs.count(e)) return *size = 48, npcs[e].saved.data();
    if (h == kBed && beds.count(e)) return *size = 4, &beds[e];
    if (h == kBase && e == kAltar) return *size = 48, base_comp;
    return nullptr;
}
KilnResult KILN_CALL w_find(uint32_t h, KilnEntity* out, uint32_t cap, uint32_t* n) {
    std::vector<KilnEntity> v;
    if (h == kSaved || h == kCommon) for (auto& [e, x] : npcs) v.push_back(e);
    if (h == kBed) for (auto& [e, x] : beds) v.push_back(e);
    *n = static_cast<uint32_t>(v.size());
    for (uint32_t i = 0; i < v.size() && i < cap; ++i) out[i] = v[i];
    return v.size() > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
bool KILN_CALL w_exists(KilnEntity e) { return npcs.count(e) || beds.count(e); }
KilnResult KILN_CALL w_position(KilnEntity e, KilnVec3* p) {
    if (npcs.count(e)) return *p = npcs[e].pos, KILN_OK;
    if (where.count(e)) return *p = where[e], KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL w_register(KilnOwner, const KilnProgramDesc*, KilnHandle* h) { return *h = 77, KILN_OK; }
int32_t KILN_CALL w_slot(KilnHandle, int32_t, KilnStr n) { return std::string(n.ptr, n.len) == "NpcCommon" ? 0 : 1; }
uint32_t prog_state = KILN_PROGRAM_ACTIVE;
KilnResult KILN_CALL w_info(KilnHandle, KilnWorldProgramInfo* i) { i->state = prog_state; return KILN_OK; }
void* KILN_CALL w_write_other(KilnProgramCtx*, uint64_t acc, KilnEntity e, uint32_t* size) {
    if (acc == 0 && npcs.count(e)) return *size = 1688, npcs[e].common.data();
    if (acc == 1 && beds.count(e)) return *size = 4, &beds[e];
    return nullptr;
}
KilnWorldApi W_{};
// spawn
KilnResult KILN_CALL s_info(KilnEntity e, KilnEntitySnapshot* s) {
    if (!npcs.count(e)) return KILN_ERR_NOT_FOUND;
    s->has_template = 1;
    std::memcpy(s->template_guid.b, npcs[e].guid, 16);
    return KILN_OK;
}
KilnResult KILN_CALL s_spawn(const KilnSpawnRequest* q, KilnEntity* out) {
    if (!q || !out) return KILN_ERR_INVALID_ARGUMENT;
    const std::string name(q->template_name.ptr, q->template_name.len);
    for (const auto& entry : roster) {
        if (entry.name != name) continue;
        const KilnEntity e = next_spawn_entity++;
        Npc n;
        std::memcpy(n.guid, entry.guid, 16);
        n.pos = use_spawn_pos_override ? spawn_pos_override : q->position;
        set_home(n, use_spawn_home_override ? spawn_home_override : q->position);
        npcs[e] = n;
        *out = e;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
KilnSpawnApi S_{};
KilnItemsApi I_{};
KilnResult KILN_CALL c_npc_command(const KilnNpcCommand* c) {
    if (!c) return KILN_ERR_INVALID_ARGUMENT;
    ++reset_calls;
    if (ignore_reset) return KILN_OK;
    for (auto& [e, n] : npcs) {
        if (npc_of_guid(n.guid) == c->npc_id) {
            n.pos = c->position;
            set_home(n, c->position);
        }
    }
    return KILN_OK;
}
KilnCreaturesApi C_{};
KilnResult KILN_CALL p_get(KilnEntity, KilnPlayer*) { return KILN_ERR_NOT_FOUND; }
KilnPlayersApi P_{};
bool KILN_CALL g_denies(KilnEntity, KilnVec3, uint32_t, uint32_t*) { return false; }
KilnGameplayApi G_{};
KilnResult KILN_CALL b_bases(KilnBuildBase* buf, size_t cap, size_t* n) {
    if (cap >= 1 && buf) {
        buf[0].altar = kAltar;
        buf[0].center = {100, 50, 100};
        buf[0].half = {40, 40, 40};
        buf[0].abandoned = 0;
    }
    *n = 1;
    return KILN_OK;
}
KilnBuildApi B_{};

// the core
void KILN_CALL a_log(KilnOwner, int32_t, KilnStr) {}
KilnResult KILN_CALL a_tick(KilnTickInfo* t) { t->step = t_step; return KILN_OK; }
KilnResult KILN_CALL a_session(KilnSessionInfo* s) { s->worlds[KILN_WORLD_SERVER] = 0x1000; s->sessions[KILN_WORLD_SERVER] = 1; return KILN_OK; }
bool KILN_CALL a_thread() { return true; }
bool KILN_CALL a_feature(KilnStr) { return true; }
KilnResult KILN_CALL a_constant(KilnStr n, int64_t* v) {
    static const std::map<std::string, int64_t> c = {
        {"survivors/npc_common.bed", 0x48}, {"survivors/npc_common.size", 1688}, {"survivors/npc_bed.npc", 0}, {"survivors/npc_bed.size", 4},
        {"survivors/npc_saved.size", 48}, {"survivors/npc_saved.home", 0}, {"survivors/base_id.size", 48}, {"survivors/base_id.abandoned", 40},
        {"survivors/npc_tpl.bed_radius", 188}};
    auto it = c.find(std::string(n.ptr, n.len));
    if (it == c.end()) return KILN_ERR_NOT_FOUND;
    *v = it->second;
    return KILN_OK;
}
KilnHandle g_post_sub_handle = 0;
KilnHandle g_gate_handle = 0;
KilnTickPostWantFn g_gate_fn = nullptr;
KilnResult KILN_CALL tp_set_gate(KilnHandle h, KilnTickPostWantFn fn, void*) {
    g_gate_handle = h;
    g_gate_fn = fn;
    return KILN_OK;
}
KilnTickPostInternalApi TP_ = {{sizeof(KilnTickPostInternalApi), KILN_TICK_POST_INTERNAL_VERSION}, &tp_set_gate};
const void* KILN_CALL a_service(KilnStr n, uint32_t) {
    const std::string s(n.ptr, n.len);
    if (s == KILN_WORLD_SERVICE) return &W_;
    if (s == KILN_SPAWN_SERVICE) return &S_;
    if (s == KILN_KNOWLEDGE_SERVICE) return &K_;
    if (s == KILN_ITEMS_SERVICE) return &I_;
    if (s == KILN_CREATURES_SERVICE) return &C_;
    if (s == KILN_PLAYERS_SERVICE) return &P_;
    if (s == KILN_GAMEPLAY_SERVICE) return &G_;
    if (s == KILN_BUILD_SERVICE) return &B_;
    if (s == KILN_TICK_POST_INTERNAL_SERVICE) return &TP_;
    return nullptr;
}
KilnResult KILN_CALL a_register(KilnOwner, KilnStr, const void*) { return KILN_OK; }
KilnResult KILN_CALL a_sub_world(KilnOwner, KilnWorldEventFn, void*, KilnHandle*) { return KILN_OK; }
KilnResult KILN_CALL a_sub_tick(KilnOwner, int32_t phase, KilnTickFn, void*, KilnHandle* out) {
    static KilnHandle next_h = 10;
    const KilnHandle h = next_h++;
    if (out) *out = h;
    if (phase == KILN_TICK_POST) g_post_sub_handle = h;
    return KILN_OK;
}
KilnResult KILN_CALL a_symbol(KilnStr, uintptr_t* out) { *out = 0; return KILN_ERR_NOT_FOUND; }
uintptr_t KILN_CALL a_world() { return 0; }
KilnApi A_{};

// one world step: Pre, the bed program, Post; the clock moves 41 ms (a dedicated server's ~24 Hz)
void step() {
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = t_step;
    on_pre(&t, nullptr);
    uint64_t iter[2] = {0, 1};
    bed_program(nullptr, iter, 0, nullptr);
    on_post(&t, nullptr);
    ++t_step;
    t_ms += 41;
}
bool done(uint64_t id, KilnSurvivorResult* r) {
    r->size = sizeof *r;
    return t_result(id, r) == KILN_OK;
}

void setup() {
    K_.header.size = sizeof K_;
    K_.status = &k_status, K_.catalog_count = &k_count, K_.npc = &k_npc, K_.grant = &k_grant, K_.result = &k_result;
    W_.header.size = sizeof W_;
    W_.component_hash = &w_hash, W_.component = &w_component, W_.find = &w_find, W_.exists = &w_exists, W_.position = &w_position;
    W_.register_program = &w_register, W_.program_slot = &w_slot, W_.program_info = &w_info, W_.write_other = &w_write_other;
    S_.header.size = sizeof S_;
    S_.entity_info = &s_info, S_.spawn = &s_spawn;
    I_.header.size = sizeof I_;
    C_.header.size = sizeof C_;
    C_.npc_command = &c_npc_command;
    P_.header.size = sizeof P_;
    P_.get = &p_get;
    G_.header.size = sizeof G_;
    G_.zone_denies = &g_denies;
    B_.header.size = sizeof B_;
    B_.bases = &b_bases;
    std::memcpy(base_comp, kBaseGuid, 16);
    base_comp[40] = 0;
    A_.size = sizeof A_;
    A_.log = &a_log, A_.tick_info = &a_tick, A_.session = &a_session, A_.on_tick_thread = &a_thread, A_.feature = &a_feature;
    A_.constant = &a_constant, A_.service = &a_service, A_.register_service = &a_register, A_.subscribe_world = &a_sub_world;
    A_.subscribe_tick = &a_sub_tick, A_.symbol = &a_symbol, A_.server_world = &a_world;
    g_clock = [] { return t_ms; };
    survivors_main(&A_, 5);
    survivors_ready();
    // two survivors: A (locked, a plain world Bool) and B (unlocked), both in the world near two beds
    for (int k = 0; k < 2; ++k) {
        Npc n;
        std::memset(n.guid, 0x40 + k, 16);
        n.pos = {100.0 + k, 50, 100};
        float home[3] = {100.0f + k, 50, 100};
        std::memcpy(n.saved.data(), home, 12);
        npcs[2000 + k] = n;
        Entry e{};
        e.npc.size = sizeof e.npc;
        e.npc.npc_id = npc_of_guid(n.guid);
        e.npc.item = 0x1234;
        e.npc.unlock.id = k == 0 ? 0x1c68d6ae : 0;
        e.npc.unlock.compare = 2, e.npc.unlock.type = 1, e.npc.unlock.compare_value = 1;
        e.npc.unlocked = k == 0 ? 0 : 1;
        e.name = k == 0 ? "NPC_A" : "NPC_B";
        std::memcpy(e.guid, n.guid, 16);
        roster.push_back(e);
    }
    // third roster survivor: unlocked, not yet in the world (for summon creation tests)
    {
        Entry e{};
        std::memset(e.guid, 0x42, 16);
        e.npc.size = sizeof e.npc;
        e.npc.npc_id = npc_of_guid(e.guid);
        e.npc.item = 0x1235;
        e.npc.unlocked = 1;
        e.name = "NPC_C";
        roster.push_back(e);
    }
    beds[3000] = 0, beds[3001] = 0;
    where[3000] = {103, 50, 100}, where[3001] = {104, 50, 100};
}
KilnSurvivorRequest req(uint32_t op, int who) {
    KilnSurvivorRequest r{};
    r.size = sizeof r;
    r.op = op;
    r.npc_id = roster[who].npc.npc_id;
    if (op == KILN_SURV_OP_ASSIGN_BED || op == KILN_SURV_OP_UNASSIGN_BED) r.authorization = KILN_SURV_AUTH_TRUSTED_SERVER;
    return r;
}

// S1: the grant is handed to kiln.knowledge and its result never comes (pending, or forgotten after 256 newer ones).
void recruit_drains() {
    roster[0].npc.unlocked = 0;
    know_results.clear();
    uint64_t id = 0;
    const KilnSurvivorRequest r = req(KILN_SURV_OP_RECRUIT, 0);
    check(t_submit(1, &r, &id) == KILN_OK, "S1: recruit accepted");
    KilnSurvivorResult res{};
    bool ended = false;
    for (int i = 0; i < 24 * 120 && !ended; ++i) {  // two minutes of steps: past the 30 s budget and its 30 s backstop
        step();
        ended = done(id, &res);
    }
    check(!(ended && res.status == KILN_SURV_TIMED_OUT && res.committed_effects == 0),
          "S1: a recruit whose grant may still land never ends TIMED_OUT with nothing written");
    // the unlock lands late (the result itself was forgotten): the request reports what happened
    roster[0].npc.unlocked = 1;
    for (int i = 0; i < 48 && !ended; ++i) {
        step();
        ended = done(id, &res);
    }
    check(ended && (res.committed_effects & KILN_SURV_KNOWLEDGE_WRITTEN) && (res.committed_effects & KILN_SURV_REGISTRY_CONFIRMED) &&
              res.status == KILN_SURV_DONE,
          "S1: the late unlock is reported as written and confirmed (status " + std::to_string(res.status) + ", effects " +
              std::to_string(res.committed_effects) + ")");
}

// S1: a grant that never answers and never lands ends INDETERMINATE (it may still land), never TIMED_OUT
void recruit_indeterminate() {
    roster[0].npc.unlocked = 0;
    uint64_t id = 0;
    const KilnSurvivorRequest r = req(KILN_SURV_OP_RECRUIT, 0);
    check(t_submit(1, &r, &id) == KILN_OK, "S1: second recruit accepted");
    KilnSurvivorResult res{};
    step();
    t_ms += 31000 + 600000;  // the budget and ten minutes of draining
    for (int i = 0; i < 5 && !done(id, &res); ++i) step();
    check(done(id, &res) && res.status == KILN_SURV_INDETERMINATE && std::string(res.reason).rfind("KnowledgeUnknown", 0) == 0,
          "S1: unanswered for the budget and ten minutes more: INDETERMINATE, may still land (status " + std::to_string(res.status) + ")");
}

// S2: two bed requests back to back on the same bed: each reads back its own write
void beds_one_at_a_time() {
    roster[0].npc.unlocked = 1;
    bed_field(2000) = 0, bed_field(2001) = 0, beds[3000] = 0, beds[3001] = 0;
    KilnSurvivorRequest a = req(KILN_SURV_OP_ASSIGN_BED, 0), b = req(KILN_SURV_OP_ASSIGN_BED, 1);
    a.bed = 3000, b.bed = 3000;
    uint64_t ia = 0, ib = 0;
    check(t_submit(1, &a, &ia) == KILN_OK && t_submit(1, &b, &ib) == KILN_OK, "S2: both accepted");
    KilnSurvivorResult ra{}, rb{};
    for (int i = 0; i < 40 && !(done(ia, &ra) && done(ib, &rb)); ++i) step();
    check(done(ia, &ra) && ra.status == KILN_SURV_DONE, "S2: the first assignment reads back its own write (status " + std::to_string(ra.status) + ": " + ra.reason + ")");
    check(done(ib, &rb) && rb.status == KILN_SURV_DONE && rb.displaced_entity == 2000, "S2: the second displaces the first after it (status " +
          std::to_string(rb.status) + ": " + rb.reason + ")");
    check(beds[3000] == roster[1].npc.npc_id && bed_field(2001) == 3000 && bed_field(2000) == 0, "S2: both ends as the second left them");
}

// S3: in the step of the write, the game itself gives the bed to another NPC before Kiln's barrier program runs
void bed_changed_in_step() {
    bed_field(2000) = 0, bed_field(2001) = 0, beds[3000] = 0, beds[3001] = 0;
    KilnSurvivorRequest a = req(KILN_SURV_OP_ASSIGN_BED, 0);
    a.bed = 3001;
    uint64_t ia = 0;
    check(t_submit(1, &a, &ia) == KILN_OK, "S3: accepted");
    // Pre takes the request; then the game's own assignment program gives bed 3001 to B; then Kiln's program runs
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = t_step;
    on_pre(&t, nullptr);
    beds[3001] = roster[1].npc.npc_id, bed_field(2001) = 3001;
    uint64_t iter[2] = {0, 1};
    bed_program(nullptr, iter, 0, nullptr);
    on_post(&t, nullptr);
    ++t_step, t_ms += 41;
    KilnSurvivorResult ra{};
    for (int i = 0; i < 10 && !done(ia, &ra); ++i) step();
    const bool one_sided = beds[3001] == roster[0].npc.npc_id && bed_field(2001) == 3001;
    check(!one_sided, "S3: no one-sided relation is left (B still names the bed Kiln gave A)");
    check(done(ia, &ra) && (ra.status != KILN_SURV_DONE || (bed_field(2001) == 0 && beds[3001] == roster[0].npc.npc_id)),
          "S3: either refused (ChangedByGame) or B was displaced at the write (status " + std::to_string(ra.status) + ": " + ra.reason + ")");
}
// Recheck (6c04c6c6): a bed request whose bed program never runs within the 30 s budget must end TimedOut without
// deadlocking the tick thread (step_bed_post failed while holding g_op_mu; finish -> release_bed_slot locks it again).
void bed_deadline_no_deadlock() {
    bed_field(2000) = 0, bed_field(2001) = 0, beds[3000] = 0, beds[3001] = 0;
    KilnSurvivorRequest a = req(KILN_SURV_OP_ASSIGN_BED, 1);
    a.bed = 3000;
    uint64_t id = 0;
    check(t_submit(1, &a, &id) == KILN_OK, "deadline: accepted");
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = t_step;
    on_pre(&t, nullptr);   // Pre takes it (the bed slot and g_op)
    on_post(&t, nullptr);  // the bed program did not run in this step
    ++t_step, t_ms += 31000;  // past the 30 s budget
    t.step = t_step;
    std::atomic<bool> back{false};
    std::thread th([&] { on_pre(&t, nullptr); on_post(&t, nullptr); back = true; });
    for (int i = 0; i < 30 && !back; ++i) std::this_thread::sleep_for(std::chrono::milliseconds(100));
    if (!back) {
        std::printf("FAIL deadline: Post did not return (deadlock on g_op_mu)\n");
        std::fflush(stdout);
        _exit(1);
    }
    th.join();
    ++t_step, t_ms += 41;
    KilnSurvivorResult r{};
    check(done(id, &r) && r.status == KILN_SURV_TIMED_OUT, "deadline: the request ends TimedOut (status " + std::to_string(r.status) + ")");
    KilnSurvivorRequest b = req(KILN_SURV_OP_ASSIGN_BED, 0);
    b.bed = 3001;
    uint64_t ib = 0;
    check(t_submit(1, &b, &ib) == KILN_OK, "deadline: the bed slot is free for the next request");
    KilnSurvivorResult rb{};
    for (int i = 0; i < 10 && !done(ib, &rb); ++i) step();
    check(done(ib, &rb) && rb.status == KILN_SURV_DONE, "deadline: the next request completes (status " + std::to_string(rb.status) + ": " + rb.reason + ")");
}
// Living Legends #38: ONLY_IF_FREE answers BedTaken instead of displacing, checked at the take and again at the write
void bed_only_if_free() {
    bed_field(2000) = 0, bed_field(2001) = 3000, beds[3000] = roster[1].npc.npc_id, beds[3001] = 0;
    KilnSurvivorRequest a = req(KILN_SURV_OP_ASSIGN_BED, 0);
    a.bed = 3000;
    a.flags = KILN_SURV_ONLY_IF_FREE;
    uint64_t ia = 0;
    check(t_submit(1, &a, &ia) == KILN_OK, "#38: accepted");
    KilnSurvivorResult ra{};
    for (int i = 0; i < 10 && !done(ia, &ra); ++i) step();
    check(done(ia, &ra) && ra.status == KILN_SURV_REFUSED && std::string(ra.reason).rfind("BedTaken", 0) == 0 && ra.displaced_entity == 0 &&
              ra.committed_effects == 0,
          "#38: a taken bed is refused BedTaken (status " + std::to_string(ra.status) + ": " + ra.reason + ")");
    check(beds[3000] == roster[1].npc.npc_id && bed_field(2001) == 3000 && bed_field(2000) == 0, "#38: B keeps the bed, A has none");
    auto unauthorized = a;
    unauthorized.authorization = KILN_SURV_AUTH_PLAYER_PERMISSIONS;
    unauthorized.actor = 9999; // not a player in this world
    uint64_t denied = 0;
    check(t_submit(1, &unauthorized, &denied) == KILN_OK, "#38: permission-checked request queued");
    KilnSurvivorResult refused{};
    for (int i = 0; i < 10 && !done(denied, &refused); ++i) step();
    check(done(denied, &refused) && refused.status == KILN_SURV_REFUSED &&
              std::string(refused.reason).rfind("ActorNotInGame", 0) == 0 && !refused.displaced_npc && !refused.displaced_entity,
          "#38: permission refusal precedes the occupant result");
    // a stale link: no bed side, but another NPC's side names it
    beds[3000] = 0;
    uint64_t ib = 0;
    check(t_submit(1, &a, &ib) == KILN_OK, "#38: accepted again");
    KilnSurvivorResult rb{};
    for (int i = 0; i < 10 && !done(ib, &rb); ++i) step();
    check(done(ib, &rb) && rb.status == KILN_SURV_REFUSED && std::string(rb.reason).rfind("BedTaken", 0) == 0,
          "#38: a bed another NPC names is taken too (status " + std::to_string(rb.status) + ": " + rb.reason + ")");
    check(bed_field(2001) == 3000, "#38: B's side untouched");
    // the game gives the free bed to B in the step of the write: BedTaken at the write, nothing written
    bed_field(2001) = 0, beds[3000] = 0;
    a.bed = 3001;
    uint64_t ic = 0;
    check(t_submit(1, &a, &ic) == KILN_OK, "#38: accepted for a free bed");
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = t_step;
    on_pre(&t, nullptr);
    beds[3001] = roster[1].npc.npc_id, bed_field(2001) = 3001;
    uint64_t iter[2] = {0, 1};
    bed_program(nullptr, iter, 0, nullptr);
    on_post(&t, nullptr);
    ++t_step, t_ms += 41;
    KilnSurvivorResult rc{};
    for (int i = 0; i < 10 && !done(ic, &rc); ++i) step();
    check(done(ic, &rc) && rc.status == KILN_SURV_REFUSED && std::string(rc.reason).rfind("BedTaken", 0) == 0,
          "#38: taken in the step of the write: BedTaken (status " + std::to_string(rc.status) + ": " + rc.reason + ")");
    check(beds[3001] == roster[1].npc.npc_id && bed_field(2001) == 3001 && bed_field(2000) == 0, "#38: B keeps the bed taken at the write");
    // Only B's side changes between Pre and the barrier. The bed still reports free.
    bed_field(2001) = 0, beds[3001] = 0;
    uint64_t one_sided = 0;
    check(t_submit(1, &a, &one_sided) == KILN_OK, "#38: accepted before a one-sided claim");
    t.step = t_step;
    on_pre(&t, nullptr);
    bed_field(2001) = 3001;
    bed_program(nullptr, iter, 0, nullptr);
    on_post(&t, nullptr);
    ++t_step, t_ms += 41;
    KilnSurvivorResult one_sided_result{};
    for (int i = 0; i < 10 && !done(one_sided, &one_sided_result); ++i) step();
    check(done(one_sided, &one_sided_result) && one_sided_result.status == KILN_SURV_REFUSED &&
              std::string(one_sided_result.reason).rfind("BedTaken", 0) == 0 && one_sided_result.committed_effects == 0 &&
              beds[3001] == 0 && bed_field(2001) == 3001 && bed_field(2000) == 0,
          "#38: a new one-sided claim at the write is refused without changing either survivor");
    // a free bed: assigned as without the flag
    bed_field(2001) = 0, beds[3001] = 0;
    uint64_t id = 0;
    check(t_submit(1, &a, &id) == KILN_OK, "#38: accepted for a free bed again");
    KilnSurvivorResult rd{};
    for (int i = 0; i < 10 && !done(id, &rd); ++i) step();
    check(done(id, &rd) && rd.status == KILN_SURV_DONE && beds[3001] == roster[0].npc.npc_id && bed_field(2000) == 3001,
          "#38: a free bed is assigned (status " + std::to_string(rd.status) + ": " + rd.reason + ")");
    // his own bed already: NoChange, never taken
    uint64_t ie = 0;
    check(t_submit(1, &a, &ie) == KILN_OK, "#38: accepted for his own bed");
    KilnSurvivorResult re{};
    for (int i = 0; i < 10 && !done(ie, &re); ++i) step();
    check(done(ie, &re) && re.status == KILN_SURV_NO_CHANGE, "#38: his own bed is no change (status " + std::to_string(re.status) + ": " + re.reason + ")");
    bed_field(2000) = 0, beds[3001] = 0;
}

// 0.2.0-dev.33.10: lazy WaitWorldJobs gating + idle observe guard on Pre
void post_idle_active_transitions() {
    check(g_gate_handle != 0 && g_gate_handle == g_post_sub_handle && g_gate_fn == &want_post,
          "lazy Post: survivors_main registered want_post via kiln.internal.tick.post");

    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = t_step;

    // 1. Idle: want_post is 0, and observe() does not run before any consumer polls t_events().
    check(want_post(&t, nullptr) == 0u, "lazy Post: idle world returns want_post == 0");
    check(!g_observed_once, "lazy Post: observe stayed skipped while no consumer polled t_events()");

    // 2. Bed request flips want_post 0 -> 1 in Pre, stays 1 through stage 20 & 21, and returns to 0 after readback.
    bed_field(2000) = 0, beds[3000] = 0;
    KilnSurvivorRequest a = req(KILN_SURV_OP_ASSIGN_BED, 0);
    a.bed = 3000;
    uint64_t id = 0;
    check(t_submit(1, &a, &id) == KILN_OK, "lazy Post: bed assign submitted");
    check(want_post(&t, nullptr) == 0u, "lazy Post: queued bed assign does not wake Post before Pre takes it");
    on_pre(&t, nullptr);  // takes bed -> stage 20
    check(want_post(&t, nullptr) == 1u, "lazy Post: active stage 20 bed write wakes WaitWorldJobs (want_post == 1)");
    uint64_t iter[2] = {0, 1};
    bed_program(nullptr, iter, 0, nullptr);
    on_post(&t, nullptr);  // advances stage 20 -> 21
    check(want_post(&t, nullptr) == 1u, "lazy Post: stage 21 readback keeps want_post == 1");
    ++t_step, t_ms += 41;
    t.step = t_step;
    on_pre(&t, nullptr);
    check(want_post(&t, nullptr) == 1u, "lazy Post: still want_post == 1 before stage 21 Post readback");
    on_post(&t, nullptr);  // finishes request
    check(want_post(&t, nullptr) == 0u, "lazy Post: returns to want_post == 0 immediately once bed request finishes");
    KilnSurvivorResult res{};
    check(done(id, &res) && res.status == KILN_SURV_DONE, "lazy Post: bed assign completed cleanly");

    // 3. Polling t_events() enables game-origin observation on Pre WITHOUT waking WaitWorldJobs (want_post stays 0).
    KilnSurvivorEvent evs[8]{};
    uint32_t n = 0;
    const uint64_t cursor0 = g_events.last();
    check(t_events(cursor0, evs, 8, &n) == KILN_OK && n == 0, "lazy Post: initial t_events() activates observer");
    check(want_post(&t, nullptr) == 0u, "lazy Post: observing survivor events never wakes WaitWorldJobs");

    // First observe call starts the 10 s settle timer, then baseline after +10 s (zero spurious events).
    g_observe_from = 0;
    g_next_observe = 0;
    g_observed_once = false;
    ++t_step, t_ms += 41;
    t.step = t_step;
    on_pre(&t, nullptr);
    check(!g_observed_once && want_post(&t, nullptr) == 0u, "lazy Post: 10 s startup settle timer still honored");
    ++t_step, t_ms += 10500;
    t.step = t_step;
    on_pre(&t, nullptr);
    check(g_observed_once && want_post(&t, nullptr) == 0u, "lazy Post: baseline captured on Pre with want_post == 0");
    check(t_events(cursor0, evs, 8, &n) == KILN_OK && n == 0, "lazy Post: baseline produces no spurious events");

    // Simulate a game-origin bed change (NPC 0 moved from bed 3000 to bed 3001) -> detected on Pre after +1 s!
    bed_field(2000) = 3001;
    beds[3000] = 0;
    beds[3001] = roster[0].npc.npc_id;
    ++t_step, t_ms += 1100;
    t.step = t_step;
    on_pre(&t, nullptr);
    check(want_post(&t, nullptr) == 0u, "lazy Post: game-origin bed change detected on Pre while want_post remains 0");
    check(t_events(cursor0, evs, 8, &n) == KILN_OK && n == 1 && evs[0].kind == KILN_SURV_EV_ASSIGNMENT_CHANGED &&
              evs[0].request == 0 && evs[0].before.bed == 3000 && evs[0].after.bed == 3001,
          "lazy Post: game-origin bed change emitted KILN_SURV_EV_ASSIGNMENT_CHANGED");

    // 4. Late observer: world already ran >10 s before any mod calls t_events() -> baseline is captured on the very
    //    next Pre without incurring an unnecessary second 10 s settle wait.
    g_events_observed.store(false, std::memory_order_release);
    g_observe_from = 0;
    g_next_observe = 0;
    g_observed_once = false;
    g_seen.clear();
    ++t_step, t_ms += 41;
    t.step = t_step;
    on_pre(&t, nullptr);  // anchors g_observe_from = t_ms + 10000 while idle
    check(!g_observed_once && g_observe_from > t_ms, "lazy Post: world start Pre anchors 10 s settle window while idle");
    ++t_step, t_ms += 11000;  // world has now been running >10 s with no event observer
    t.step = t_step;
    const uint64_t cursor1 = g_events.last();
    check(t_events(cursor1, evs, 8, &n) == KILN_OK && n == 0, "lazy Post: late t_events() activates observer after >10 s");
    on_pre(&t, nullptr);
    check(g_observed_once && want_post(&t, nullptr) == 0u,
          "lazy Post: late observer captures baseline immediately on next Pre (no extra 10 s blind spot)");

    bed_field(2000) = 0, beds[3001] = 0;
}

KilnSurvivorRequest summon_req(int who, KilnVec3 pos) {
    KilnSurvivorRequest r = req(KILN_SURV_OP_SUMMON, who);
    std::memcpy(r.base_id, kBaseGuid, 16);
    r.position = pos;
    return r;
}

void remove_npc_c() {
    for (auto it = npcs.begin(); it != npcs.end();) {
        if (npc_of_guid(it->second.guid) == roster[2].npc.npc_id) it = npcs.erase(it);
        else ++it;
    }
}

KilnEntity find_npc_c() {
    for (const auto& [e, n] : npcs)
        if (npc_of_guid(n.guid) == roster[2].npc.npc_id) return e;
    return 0;
}

// A newly spawned villager with a brain stands at its spot, then walks away after ~1.8 s (before the 3 s settle check).
// It stays alive, alone and with its home: the summon must confirm DONE, not NotConfirmed position=0.
void summon_new_villager_walks_off() {
    remove_npc_c();
    use_spawn_pos_override = use_spawn_home_override = ignore_reset = false;
    const KilnVec3 want{110, 50, 110};
    const KilnSurvivorRequest r = summon_req(2, want);
    uint64_t id = 0;
    check(t_submit(1, &r, &id) == KILN_OK, "summon-walk: accepted");
    KilnSurvivorResult res{};
    // ~1.8 s (44 steps * 41 ms = 1804 ms): villager spawns and stands at want
    for (int i = 0; i < 44; ++i) step();
    const KilnEntity e = find_npc_c();
    check(e != 0 && !done(id, &res), "summon-walk: spawned and still settling at 1.8 s");
    // Brain starts and walks the villager 6 m away while home stays at want
    npcs[e].pos = {116, 50, 110};
    for (int i = 0; i < 50 && !done(id, &res); ++i) step();  // past 3.0 s (~3.85 s total)
    check(done(id, &res) && res.status == KILN_SURV_DONE && (res.committed_effects & KILN_SURV_ENTITY_CREATED),
          "summon-walk: confirmed after 3 s although it walked off at 1.8 s (status " + std::to_string(res.status) + ": " + res.reason + ")");
    // Drain to terminal if unfixed so later tests stay clean
    if (!done(id, &res)) {
        t_ms += 31000;
        for (int i = 0; i < 5 && !done(id, &res); ++i) step();
    }
    remove_npc_c();
}

// A newly spawned villager that NEVER stood within 1 m of its requested spot is still NotConfirmed.
void summon_new_villager_never_stood() {
    remove_npc_c();
    use_spawn_pos_override = true;
    spawn_pos_override = {120, 50, 110};  // 10 m off from want from the start
    use_spawn_home_override = false;
    ignore_reset = false;
    const KilnVec3 want{110, 50, 110};
    const KilnSurvivorRequest r = summon_req(2, want);
    uint64_t id = 0;
    check(t_submit(1, &r, &id) == KILN_OK, "summon-never: accepted");
    for (int i = 0; i < 80; ++i) step();  // > 3 s
    KilnSurvivorResult res{};
    check(!done(id, &res), "summon-never: not confirmed at 3 s when it never stood at want");
    t_ms += 31000;
    for (int i = 0; i < 5 && !done(id, &res); ++i) step();
    check(done(id, &res) && res.status == KILN_SURV_PARTIAL && std::string(res.reason).find("position=0") != std::string::npos,
          "summon-never: ends PARTIAL NotConfirmed position=0 (status " + std::to_string(res.status) + ": " + res.reason + ")");
    use_spawn_pos_override = false;
    remove_npc_c();
}

// A new villager that stood at its place and walked off still fails if it despawns, loses its home or gets a duplicate before 3 s.
void summon_new_villager_must_still_live_alone_with_home() {
    const KilnVec3 want{110, 50, 110};
    use_spawn_pos_override = use_spawn_home_override = ignore_reset = false;

    // 1. Despawns before 3 s
    remove_npc_c();
    uint64_t id1 = 0;
    const KilnSurvivorRequest r = summon_req(2, want);
    check(t_submit(1, &r, &id1) == KILN_OK, "summon-despawn: accepted");
    for (int i = 0; i < 15; ++i) step();
    const KilnEntity e1 = find_npc_c();
    npcs[e1].pos = {116, 50, 110};
    for (int i = 0; i < 5; ++i) step();
    npcs.erase(e1);
    KilnSurvivorResult res1{};
    for (int i = 0; i < 5 && !done(id1, &res1); ++i) step();
    check(done(id1, &res1) && res1.status == KILN_SURV_PARTIAL && std::string(res1.reason).rfind("Despawned:", 0) == 0,
          "summon-despawn: fails Despawned even after standing there (status " + std::to_string(res1.status) + ": " + res1.reason + ")");

    // 2. Home moved elsewhere before 3 s
    remove_npc_c();
    uint64_t id2 = 0;
    check(t_submit(1, &r, &id2) == KILN_OK, "summon-home-lost: accepted");
    for (int i = 0; i < 15; ++i) step();
    const KilnEntity e2 = find_npc_c();
    npcs[e2].pos = {116, 50, 110};
    set_home(npcs[e2], {130, 50, 110});
    for (int i = 0; i < 70; ++i) step();
    KilnSurvivorResult res2{};
    check(!done(id2, &res2), "summon-home-lost: not confirmed at 3 s when home changed");
    t_ms += 31000;
    for (int i = 0; i < 5 && !done(id2, &res2); ++i) step();
    check(done(id2, &res2) && res2.status == KILN_SURV_PARTIAL && std::string(res2.reason).find("home=0") != std::string::npos,
          "summon-home-lost: fails NotConfirmed home=0 (status " + std::to_string(res2.status) + ": " + res2.reason + ")");

    // 3. Duplicate appears before 3 s
    remove_npc_c();
    uint64_t id3 = 0;
    check(t_submit(1, &r, &id3) == KILN_OK, "summon-dup: accepted");
    for (int i = 0; i < 15; ++i) step();
    const KilnEntity e3 = find_npc_c();
    npcs[e3].pos = {116, 50, 110};
    Npc dup = npcs[e3];
    npcs[next_spawn_entity++] = dup;
    for (int i = 0; i < 70; ++i) step();
    KilnSurvivorResult res3{};
    check(!done(id3, &res3), "summon-dup: not confirmed at 3 s with duplicate");
    t_ms += 31000;
    for (int i = 0; i < 5 && !done(id3, &res3); ++i) step();
    check(done(id3, &res3) && res3.status == KILN_SURV_PARTIAL && std::string(res3.reason).find("unique=2") != std::string::npos,
          "summon-dup: fails NotConfirmed unique=2 (status " + std::to_string(res3.status) + ": " + res3.reason + ")");
    remove_npc_c();
}

// Existing villager moved (moved_entity): normal Reset confirms at once, and a villager already at want (no-op branch)
// that steps past 1 m between stage 10 and stage 12 still confirms NO_CHANGE instead of timing out NotConfirmed.
void summon_moved_villager() {
    use_spawn_pos_override = use_spawn_home_override = ignore_reset = false;
    const KilnVec3 want{112, 50, 112};
    // 1. Move NPC_B (entity 2001) from {101, 50, 100} to want
    npcs[2001].pos = {101, 50, 100};
    set_home(npcs[2001], {101, 50, 100});
    reset_calls = 0;
    uint64_t id1 = 0;
    const KilnSurvivorRequest r = summon_req(1, want);
    check(t_submit(1, &r, &id1) == KILN_OK, "summon-move: accepted");
    KilnSurvivorResult res1{};
    for (int i = 0; i < 5 && !done(id1, &res1); ++i) step();
    check(done(id1, &res1) && res1.status == KILN_SURV_DONE && (res1.committed_effects & KILN_SURV_HOME_MOVED) && reset_calls == 1,
          "summon-move: existing villager moves and confirms immediately (status " + std::to_string(res1.status) + ": " + res1.reason + ")");

    // 2. No-op move: NPC_B is at home == want and 0.9 m away in stage 10 (no Reset sent), then steps to 3 m before stage 12
    npcs[2001].pos = {112.9, 50, 112};
    set_home(npcs[2001], want);
    reset_calls = 0;
    uint64_t id2 = 0;
    check(t_submit(1, &r, &id2) == KILN_OK, "summon-noop-walk: accepted");
    step();  // step 1: take() -> start_recruit -> stage=3 (unlocked)
    step();  // step 2: stage 3->10, stage 10 sees home == want and pos 0.9 m -> sets stage 12
    KilnSurvivorResult res2{};
    check(!done(id2, &res2), "summon-noop-walk: waiting for stage 12 after stage 10 saw 0.9 m");
    npcs[2001].pos = {115.0, 50, 112};
    for (int i = 0; i < 5 && !done(id2, &res2); ++i) step();
    check(done(id2, &res2) && res2.status == KILN_SURV_NO_CHANGE && reset_calls == 0,
          "summon-noop-walk: already at place in stage 10 confirms NO_CHANGE even if it steps past 1 m before stage 12 (status " +
              std::to_string(res2.status) + ": " + res2.reason + ")");
    if (!done(id2, &res2)) {
        t_ms += 31000;
        for (int i = 0; i < 5 && !done(id2, &res2); ++i) step();
    }
    // restore NPC_B
    npcs[2001].pos = {101, 50, 100};
    set_home(npcs[2001], {101, 50, 100});
}
}  // namespace

int main() {
    setup();
    recruit_drains();
    recruit_indeterminate();
    beds_one_at_a_time();
    bed_changed_in_step();
    bed_deadline_no_deadlock();
    bed_only_if_free();
    post_idle_active_transitions();
    summon_new_villager_walks_off();
    summon_new_villager_never_stood();
    summon_new_villager_must_still_live_alone_with_home();
    summon_moved_villager();
    // N4: the world refused the bed program after on_ready: survivors.assign is no longer advertised
    prog_state = KILN_PROGRAM_REFUSED;
    publish_caps();
    KilnSurvivorsStatus st{};
    st.size = sizeof st;
    check(t_status(&st) == KILN_OK && st.assign == 0, "N4: a refused bed program takes survivors.assign down");
    prog_state = KILN_PROGRAM_ACTIVE;
    std::printf("survivors_flow_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
