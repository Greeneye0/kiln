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
uint8_t KILN_CALL deny(const KilnSurvivorStaff* s, uint8_t after) {
    assert(s->size == sizeof *s && s->player == 704 && s->npc_id);
    if (s->bed) assert(s->bed == 501 && !after);
    ++calls;
    accepted += after;
    return 1;
}

// Drive both production callbacks with generated frames. Model the game's no-match bed
// branch and the actor builder's success byte, including the hosted prediction world.
void apply(uintptr_t params, uint32_t npc, const staff::Layout& layout) {
    calls = accepted = 0;
    KilnGateFunctionsApi gate{};
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.call = [](KilnOwner, uint32_t id, KilnCallFrame* f) -> KilnResult {
        if (id == gf::items::jobStorage::kStableId) f->rax = storage;
        else if (id == gf::world::currentEntityId::kStableId) {
            *reinterpret_cast<uint32_t*>(f->gpr[1]) = 704;
            f->rax = f->gpr[1];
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
    auto assign = [&] {
        KilnRegisters r{};
        r.r13 = frame.gpr[0];
        r.rdi = 501;
        r.rax = npc;
        staff::bed::ModifyEvent e(&r, 0);
        staff::before_bed(e);
        e.flush_(&r);
        return r.rax;
    };
    assert(assign() == 0 && calls == 3);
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
    assert(calls == 3 && !before.cancelled());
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
