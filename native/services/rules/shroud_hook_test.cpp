// SPDX-License-Identifier: MIT
// Run the production Shroud hook (rules.cpp, with the real rule snapshots) inside a small copy of the game's
// fog_resistance_update (docs/re/rules.md 5): on a server, and in a joined player's own game, which runs the same program
// on its predicted copy of the player and has only the local player's rules.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "fake_gf.h"
#include "game_functions/rules.g.h"
#include "services/kiln_client.h"
#include <windows.h>  // tests/stubs: __try / __except for the hook's fault guard

// The hook sits in rules.cpp's Windows-only part: test-rules.sh cuts it out, with glide_rules, into rules_shroud.inc,
// compiled here with what rules.cpp keeps around it.
namespace {
namespace gf = kiln::gate::functions;
using ShroudTap = gf::rules::fogResistanceUpdate::tap_shroudDrain;
constexpr uint64_t kInFogBit = 1ull << 13;
struct Layout {
    int64_t fog_attr = 0, fog_actor = 0, fog_state = 0;
} L;
const KilnClientApi* g_client = nullptr;
int lookups = 0;
uint32_t current_entity_of(void* ctx) {
    ++lookups;
    return *static_cast<uint32_t*>(ctx);
}
#include "rules_shroud.inc"
}  // namespace

#include <cstdlib>

namespace {
int failures = 0;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }

uint32_t local = 0;  // the joined client's own player
KilnResult KILN_CALL client_state(KilnClientState* out) {
    out->local_player = local;
    return KILN_OK;
}

// One player as one of the game's worlds holds them, and the program that drains their Shroud timer.
struct Player {
    uint32_t entity = 3;
    struct {
        uint32_t group = 0;
        uint16_t values = 8;
        uint8_t flags = 1, count = 6;
        int32_t value[6] = {};
    } fog;
    struct {
        uint64_t before = 0, state = 0;
    } actor;
    int health = 100;
    double rest = 0.0;  // FogResistanceState.accumulatedValue

    explicit Player(uint32_t e, int32_t timer = 300) : entity(e) {
        fog.value[1] = timer;
        fog.value[4] = 300;
    }
    int32_t timer() const { return fog.value[1]; }
    bool in_fog() const { return actor.state & kInFogBit; }

    // fog_resistance_update for one step in fog type `type`
    void step(uint8_t type, double dt = 0.1) {
        actor.state &= ~kInFogBit;
        if (health == 0) return;
        uintptr_t stack[4] = {};
        stack[1] = reinterpret_cast<uintptr_t>(&fog);
        stack[2] = reinterpret_cast<uintptr_t>(&actor);
        KilnRegisters r{};
        r.rbx = 0xabcd00u | type;
        r.r15 = reinterpret_cast<uintptr_t>(&entity);
        r.rsp = reinterpret_cast<uintptr_t>(stack);
        r.r13 = 1;
        r.r12 = 4;
        auto ev = ShroudTap::ModifyEvent::from_regs_(&r, 0);
        hk_shroud(ev);
        ev.flush_(&r);
        const auto bl = static_cast<uint8_t>(r.rbx);
        if (bl < 2) {
            fog.value[1] = std::min(fog.value[4], fog.value[1] + static_cast<int32_t>(std::ceil(25.0 * dt)));
            return;
        }
        if (bl == 2 || bl == 3) {
            actor.state |= kInFogBit;
            rest += dt * (bl == 3 ? 100.0 : 1.0);
            const auto whole = static_cast<int32_t>(rest);
            rest -= whole;
            fog.value[1] = std::max(0, fog.value[1] - whole);
        }
        if (fog.value[1] < 1) health = 0;
    }
    // the red ground's own drain, which does not go through the program: 3 % of the most, straight off the timer
    void red_ground() { fog.value[1] = std::max(0, fog.value[1] - 9); }
};
}  // namespace

int main() {
    L.fog_attr = 8;
    L.fog_actor = 16;
    L.fog_state = 8;
    KilnClientApi client{};
    client.state = &client_state;
    KilnRulesPlayer creative = kDefault;
    creative.flags = KILN_RULES_SHROUD_FREEZE;

    {
        Player p(3);
        for (int i = 0; i < 40; ++i) p.step(3);
        check(p.health == 0 && lookups == 0, "no rules anywhere: the deadly Shroud kills as in the game, and nothing is looked up");
    }

    // ---- the server: per-entity rules ----
    store(g_players[3], &creative);
    {
        Player p(3), other(4);
        for (int i = 0; i < 40; ++i) p.step(3), other.step(3);
        check(p.health == 100 && p.timer() == 300 && p.in_fog(), "server: a frozen timer stands still in the deadly Shroud, still marked in the Shroud");
        check(other.health == 0, "server: another player without the rule dies as in the game");
        bool alive = true;
        for (int i = 0; i < 400; ++i) {
            p.red_ground();
            p.step(3);
            alive = alive && p.health == 100;
        }
        check(alive && p.timer() < 10, "server: red ground empties the timer, and the player lives");
    }
    store(g_players[3], nullptr);

    // ---- a joined player's own game: only the local player's rules ----
    g_client = &client;
    local = 7;
    store(g_local, &creative);
    {
        Player p(7);
        for (int i = 0; i < 40; ++i) p.step(3);
        check(p.health == 100 && p.timer() == 300, "joined game: the prediction holds the local player's timer like the server");
        // each snapshot sets the predicted player to the server's values (an empty timer, alive); then it runs ahead
        bool alive = true;
        for (int snapshot = 0; snapshot < 50; ++snapshot) {
            Player ahead(7, snapshot & 1);
            for (int i = 0; i < 6; ++i) {
                ahead.red_ground();
                ahead.step(3);
                alive = alive && ahead.health == 100;
            }
        }
        check(alive, "joined game: with the timer empty in red ground the prediction never kills the player the server keeps alive");
        Player low(7, 0);
        for (int i = 0; i < 6; ++i) low.step(2);
        check(low.health == 100 && low.timer() > 0, "joined game: an empty timer recovers in the dangerous Shroud too");
        Player other(8);
        for (int i = 0; i < 40; ++i) other.step(3);
        check(other.health == 0, "joined game: another player's Shroud stays the game's");
        local = 0;
        Player unknown(7);
        for (int i = 0; i < 40; ++i) unknown.step(3);
        check(unknown.health == 0, "joined game: while the local player is not known, nothing changes");
        local = 7;
    }
    store(g_local, nullptr);
    {
        lookups = 0;
        Player p(7);
        for (int i = 0; i < 40; ++i) p.step(3);
        check(p.health == 0 && lookups == 0, "joined game: the rule taken back, the Shroud kills again");
    }
    check(S.faults.load() == 0, "no fault");
    std::printf("%s\n", failures ? "FAILED" : "all Shroud hook checks passed");
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}
