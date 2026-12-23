// SPDX-License-Identifier: MIT
// Runs the boot cook's actual option assignments with a tiny combined registry, and boot.cpp's count of the mods' effects
// that asks for the larger table.
#include "cook/vfxcook.h"
#include "ledger.h"
#include "services/kiln_assets_vfx.h"

#include <cstdio>
#include <set>
#include <string>
#include <vector>

namespace kvb {
ojson parse_relaxed(const std::string& text) { return ojson::parse(text, nullptr, false, true); }  // pack.cpp's, without the cook
}

namespace kvx::expansion {
int g_asked = 0;
uint32_t g_need = 0, g_answer = 4096;
uint32_t room_for(uint32_t need) {
    ++g_asked, g_need = need;
    return g_answer;
}
}  // namespace kvx::expansion

namespace {
using namespace kvx;
using kvb::ojson;
#include "ask_room.inc"

int g_set = 0;
uint32_t g_capacity = 2048;
KilnResult KILN_CALL fake_budget(KilnAssetsVfxBudget* out) {
    out->capacity = g_capacity, out->game = 1611, out->reserved = 0;
    return KILN_OK;
}
KilnResult KILN_CALL fake_set(KilnOwner, uint32_t capacity) {
    ++g_set, g_capacity = capacity;
    return KILN_OK;
}
// One mod with `blocks` effects, split over a data file and a stored one.
std::vector<kvb::ModInput> mods_with(uint32_t blocks) {
    kvb::ModInput m;
    m.id = "pack";
    std::string a = "{\"vfx\":{", b = "{\"vfx\":{";
    for (uint32_t i = 0; i < blocks; ++i) {
        std::string& to = i % 2 ? a : b;
        to += std::string(to.back() == '{' ? "" : ",") + "\"fx" + std::to_string(i) + "\":{}";
    }
    m.documents.emplace_back("blocks/a.json", a + "},\"materials\":{\"x\":{}}} // relaxed");
    m.documents.emplace_back("pending/b.json", b + "}}");
    m.documents.emplace_back("blocks/other.json", "[]");
    return {m};
}
bool ask_case(uint32_t blocks, int asked, uint32_t admission, uint32_t archive = 1611) {
    KilnAssetsVfxApi api{};
    api.budget = &fake_budget, api.set_capacity = &fake_set;
    expansion::g_asked = g_set = 0;
    g_capacity = 2048;
    ledger::Boot b;
    b.admission = 2048, b.game_vfx = 1611;
    ask_room(mods_with(blocks), archive, &api, 1, &b);
    if (expansion::g_asked == asked && g_set == asked && b.admission == admission) return true;
    std::fprintf(stderr, "FAIL: %u blocks: asked %d time(s), admission %u\n", blocks, expansion::g_asked, b.admission);
    return false;
}
}  // namespace

int main() {
    if (!ask_case(437, 0, 2048) || !ask_case(438, 1, 4096)) return 1;
    if (kvx::expansion::g_need != 2049) return std::fprintf(stderr, "FAIL: need %u\n", kvx::expansion::g_need), 1;
    // another loader added 40 effects to the archive: they need room too; an archive that says less changes nothing
    if (!ask_case(397, 0, 2048, 1651) || !ask_case(398, 1, 4096, 1651) || kvx::expansion::g_need != 2049 || !ask_case(437, 0, 2048, 0))
        return std::fprintf(stderr, "FAIL: another loader's effects are not counted\n"), 1;
    {
        // a block a mod's code stored for the next start is the effect its data file defines, also under a new name: one place
        auto mods = mods_with(437);
        mods[0].documents.emplace_back("pending/again.json", mods[0].documents[0].second);
        mods[0].documents.emplace_back("pending/renamed.json", "{\"vfx\":{\"new\":{\"was\":\"fx0\"}}}");
        KilnAssetsVfxApi api{};
        api.budget = &fake_budget, api.set_capacity = &fake_set;
        expansion::g_asked = g_set = 0, g_capacity = 2048;
        ledger::Boot b;
        b.admission = 2048, b.game_vfx = 1611;
        ask_room(mods, 1611, &api, 1, &b);
        if (expansion::g_asked || b.admission != 2048)
            return std::fprintf(stderr, "FAIL: 437 effects, some stored twice: asked %d time(s) for %u\n", expansion::g_asked, expansion::g_need), 1;
        std::puts("PASS VFX room: an effect in two files takes one place");
    }
    kvx::expansion::g_answer = 2048;  // no larger table here: the cook admits against the stock one
    ledger::Boot off;
    off.admission = 2048, off.game_vfx = 1611;
    KilnAssetsVfxApi api{};
    api.budget = &fake_budget, api.set_capacity = &fake_set;
    g_set = 0, g_capacity = 2048;
    ask_room(mods_with(438), 1611, &api, 1, &off);
    if (g_set || off.admission != 2048) return std::fprintf(stderr, "FAIL: a stock answer changed the admission\n"), 1;
    std::puts("PASS VFX room: 437 blocks ask for none, 438 ask once, a stock answer changes nothing");

    kvb::GameCounts g_game{};
    g_game.vfx = 1575;
    struct { struct { uint32_t admission, reserved; } b; } lb{{2048, 1}};
#include "asset_admission.inc"
    kvb::Budget budget(opt.game, opt.capacity);
    kvb::BudgetNeed pack;
    pack.vfx = 473;
    std::string reason;
    const bool accepted = budget.try_add(pack, &reason);
    const uint32_t type_list_count = g_game.vfx + lb.b.reserved + budget.used_vfx();
    if (accepted || type_list_count > lb.b.admission) {
        std::fprintf(stderr, "FAIL: %u original + %u raw asset + %u cooked = %u VFX reach a %u-entry registry\n",
                     g_game.vfx, lb.b.reserved, budget.used_vfx(), type_list_count, lb.b.admission);
        return 1;
    }
    pack.vfx = 472;
    if (reason != "VFX: needs 473, 472 left" || !budget.try_add(pack, nullptr) ||
        g_game.vfx + lb.b.reserved + budget.used_vfx() != lb.b.admission) {
        std::fprintf(stderr, "FAIL: a fitting pack must fill the registry, refusal was %s\n", reason.c_str());
        return 1;
    }
    std::puts("PASS VFX boot admission: 473 refused, 472 fit with one external VFX resource");
}
