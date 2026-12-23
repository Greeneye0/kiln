// SPDX-License-Identifier: MIT
// Run the generated register views of the two dynamic-model taps through the production decisions (attachment hiding
// first, then the model change, as their order in the gameFunctions registry says) against a small copy of what the
// game's program does between them: the "model changed" jump destroys the instance and comes back to the taps.
#undef NDEBUG
#include <cassert>
#include <cstdio>
#include <deque>
#include <functional>
#include <map>
#include <set>
#include <thread>
#include <utility>
#include <vector>

#include "attachment_visibility.h"
#include "creature_model_core.h"
#include "game_functions/visuals.g.h"

using ModelTap = kiln::gate::functions::visuals::dynamicRenderModel::tap_creatureModel;
using HideTap = kiln::gate::functions::visuals::dynamicRenderModel::tap_attachmentHide;
using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;
using kcm::Guid;

namespace {

constexpr Guid kHorse{0x1111, 0x2222}, kArmour{0x3333, 0x4444}, kBlack{0x5555, 0x6666}, kSpiderStandIn{0x7777, 0x8888};
constexpr Guid kHorseTemplate{0xaaaa, 0xbbbb}, kCowTemplate{0xcccc, 0xdddd};
constexpr uint64_t kChanged = 0x30cbf3, kTapAt = 0x30cca4;

struct Body {
    uint32_t handle = 0;
    Guid model{};
};

struct Game {
    std::map<uint32_t, Guid> templates;
    std::map<uint32_t, Body> bodies;
    uint32_t drawing = 0;  // the creature the program is on
    std::set<uint64_t> loading, broken;  // by Guid.lo
    std::deque<Guid> pool;               // acquired models, stable addresses
    int held = 0, acquired = 0, released = 0, lookups = 0;
    int manager = 0;
    bool waits = true, destroys = true, hidden = false;
    uint32_t next_handle = 1;
    std::function<void()> meanwhile;  // runs once in the middle of a step: another thread's set

    bool current(void* context, uint32_t* id) {
        assert(context == this);
        ++lookups;
        *id = drawing;
        return true;
    }
    bool template_matches(uint32_t entity, const Guid& t) { return templates.count(entity) && templates[entity] == t; }
    bool gone(uint32_t entity, const Guid& t) { return !template_matches(entity, t); }
    bool handle(void* stack, uint32_t* out) {
        assert(stack == &templates);
        *out = bodies[drawing].handle;
        return true;
    }
    void* models(void* frame) {
        assert(frame == &bodies);
        if (auto now = std::exchange(meanwhile, nullptr)) now();
        return &manager;
    }
    bool drawn(void* frame, uint32_t h, void** model, Guid* guid) {
        assert(frame == &bodies && h == bodies[drawing].handle);
        *guid = bodies[drawing].model;
        *model = guid;
        return true;
    }
    bool can_wait() { return waits; }
    bool ready(void* m, void* model, bool* failed) {
        assert(m == &manager);
        const Guid g = *static_cast<Guid*>(model);
        *failed = broken.count(g.lo) != 0;
        return !waits || (!loading.count(g.lo) && !*failed);
    }
    void* acquire(void* m, const Guid& g) {
        assert(m == &manager);
        ++acquired;
        ++held;
        pool.push_back(g);
        return &pool.back();
    }
    void release(void* m, void* model) {
        assert(m == &manager && model);
        ++released;
        --held;
        assert(held >= 0);
    }
    void* model_changed() { return reinterpret_cast<void*>(kChanged); }
};

struct World {
    kcm::Table table;
    kav::VisibilityPlan hide;
    Game game;
    Clock::time_point now = Clock::time_point{} + 1h;
    Guid own = kHorse;  // what the program loaded from the creature's ModelResource (or its arachnophobia stand-in)

    World() {
        game.templates[8000] = kHorseTemplate;
        game.templates[8001] = kHorseTemplate;
        game.templates[9000] = kCowTemplate;
    }

    KilnResult set(KilnOwner owner, uint32_t entity, Guid model, uint32_t refusal = 0, uint32_t flags = 0) {
        const kcm::Row row{entity, kHorseTemplate, model, kHorse, refusal};
        return table.set(owner, &row, 1, flags);
    }
    KilnResult clear(KilnOwner owner, uint32_t entity) { return set(owner, entity, Guid{}); }

    struct Step {
        int jumps = 0;
        bool hidden = false;
        Guid argument{};  // rbx:rdi as the program went on with it
    };

    // One creature through the program: both taps, the jump if asked for, then the game's create.
    void run(uint32_t entity, Clock::duration for_long) {
        for (const auto end = now + for_long; now < end;) draw(entity);
    }
    Step draw(uint32_t entity) {
        game.drawing = entity;
        Step out;
        uint8_t input[2]{};
        for (int pass = 0; pass < 2; ++pass) {
            KilnRegisters regs{};
            regs.r14 = reinterpret_cast<uintptr_t>(&game);
            regs.rsp = reinterpret_cast<uintptr_t>(&game.templates);
            regs.rbp = reinterpret_cast<uintptr_t>(&game.bodies);
            regs.rbx = own.lo;
            regs.rdi = own.hi;
            regs.rcx = reinterpret_cast<uintptr_t>(input);
            regs.rip = kTapAt;
            HideTap::ModifyEvent first(&regs, 0);
            hide.apply(first, [&](void*, uint32_t* id) { *id = entity; return true; },
                       [&](uint32_t, uint64_t, const KilnVisualsAttachment&) { return true; }, now);
            first.flush_(&regs);
            ModelTap::ModifyEvent second(&regs, 0);
            table.apply(second, game, now);
            second.flush_(&regs);
            assert(regs.r14 == reinterpret_cast<uintptr_t>(&game) && regs.rsp == reinterpret_cast<uintptr_t>(&game.templates) &&
                   regs.rbp == reinterpret_cast<uintptr_t>(&game.bodies));
            out.hidden = regs.rcx != reinterpret_cast<uintptr_t>(input);
            out.argument = Guid{regs.rbx, regs.rdi};
            if (regs.rip == kChanged) {
                assert(pass == 0 && "a second jump in one pass would never end");
                ++out.jumps;
                if (game.destroys) game.bodies[entity] = Body{};
                continue;
            }
            assert(regs.rip == kTapAt);
            break;
        }
        if (out.hidden || game.hidden) {
            game.bodies[entity] = Body{};
        } else if (!game.bodies[entity].handle) {
            game.bodies[entity] = Body{game.next_handle++, out.argument};
        }
        now += 16ms;
        return out;
    }

    kcm::Seen seen(uint32_t entity) {
        kcm::Seen s{};
        const bool found = table.query(entity, &s);
        assert(found);
        return s;
    }
    bool row(uint32_t entity) {
        kcm::Seen s{};
        return table.query(entity, &s);
    }
};

// A creature with its own body already drawn.
void give_body(World& w) {
    w.draw(8000);
    assert(w.game.bodies[8000].model == kHorse);
}

void nothing_chosen_touches_nothing() {
    World w;
    assert(!w.table.wanted());
    w.draw(8000);
    assert(w.game.bodies[8000].model == kHorse && !w.game.lookups);
    assert(w.set(1, 8000, kArmour) == KILN_OK && w.table.wanted());
    w.own = kBlack;  // another model: one lookup in the plan, no game call
    w.draw(9000);
    assert(!w.game.lookups && w.game.bodies[9000].model == kBlack);
    w.own = kHorse;
    const auto other = w.draw(8001);  // another creature with the same own model
    assert(!other.jumps && other.argument == kHorse && w.game.bodies[8001].model == kHorse);
    w.game.templates[8000] = kCowTemplate;  // the id was given to another creature
    assert(w.draw(8000).argument == kHorse && !w.game.acquired);
    assert(w.set(0, 8000, kArmour) == KILN_ERR_INVALID_ARGUMENT);
    assert(w.set(1, 0, kArmour) == KILN_ERR_INVALID_ARGUMENT);
}

void a_new_body_is_made_with_the_chosen_model() {
    World w;
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.game.loading.insert(kArmour.lo);
    const auto first = w.draw(8000);
    assert(!first.jumps && first.argument == kArmour && w.game.bodies[8000].model == kArmour);
    assert(w.seen(8000).state == kcm::kLoading && w.seen(8000).drawn.zero() && !w.seen(8000).revision);
    w.draw(8000);
    assert(w.seen(8000).state == kcm::kLoading && !w.seen(8000).revision && !w.game.acquired);
    w.game.loading.clear();
    w.draw(8000);
    // first sight: drawn, chosen, nothing changed for a watcher
    assert(w.seen(8000).state == kcm::kChosen && w.seen(8000).drawn == kArmour && w.seen(8000).revision == 1);
}

void a_live_body_changes_only_once_the_new_model_is_loaded() {
    World w;
    give_body(w);
    w.game.loading.insert(kArmour.lo);
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    for (int i = 0; i < 5; ++i) {
        const auto s = w.draw(8000);
        assert(!s.jumps && w.game.bodies[8000].model == kHorse);
    }
    assert(w.game.acquired == 1 && w.game.held == 1);
    assert(w.seen(8000).state == kcm::kLoading && w.seen(8000).drawn == kHorse && w.seen(8000).revision == 1);
    w.game.loading.clear();
    const auto swap = w.draw(8000);
    // old and new change places in one pass, and Kiln's reference is still held while the new body takes its own
    assert(swap.jumps == 1 && w.game.bodies[8000].model == kArmour && w.game.held == 1);
    assert(!w.draw(8000).jumps);
    assert(!w.game.held && w.game.acquired == 1 && w.game.released == 1);
    assert(w.seen(8000).state == kcm::kChosen && w.seen(8000).drawn == kArmour && w.seen(8000).revision == 2);
    for (int i = 0; i < 3; ++i) assert(!w.draw(8000).jumps);
    assert(w.game.acquired == 1);
}

void back_to_the_own_model() {
    World w;
    give_body(w);
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    assert(w.clear(1, 8000) == KILN_OK && w.row(8000) && w.table.wanted());
    assert(w.draw(8000).jumps == 1 && w.game.bodies[8000].model == kHorse);
    w.draw(8000);
    assert(!w.row(8000) && !w.table.wanted() && !w.game.held && w.game.acquired == w.game.released);
    // never drawn with another model: a clear drops the row at once
    assert(w.set(1, 8001, kArmour) == KILN_OK && w.clear(1, 8001) == KILN_OK && !w.row(8001) && !w.table.wanted());
    // a revert whose creature is gone doesn't stay for ever
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    assert(w.clear(1, 8000) == KILN_OK && w.row(8000));
    w.game.templates.erase(8000);
    w.own = kBlack;
    w.run(9000, 2s);
    assert(!w.row(8000) && !w.table.wanted());
}

void hidden_wins_and_hiding_still_matches() {
    World w;
    KilnVisualsAttachmentHide hidden{};
    auto& a = hidden.attachment;
    a.size = sizeof a;
    a.child = 8000;
    a.parent = 5000;
    a.incarnation = a.parent_incarnation = 1;
    a.flags = KILN_VISUALS_ATTACH_DYNAMIC;
    a.session = 72;
    a.template_guid[0] = 5;
    kHorse.put(a.model_guid);  // hiding names a creature by its own model
    hidden.remaining_ms = 60000;
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    assert(w.hide.replace(2, 3, 11, &hidden, 1, w.now) == KILN_OK);
    for (int i = 0; i < 3; ++i) {
        const auto s = w.draw(8000);
        assert(s.hidden && !s.jumps && !w.game.bodies[8000].handle);
    }
    assert(w.hide.replace(2, 0, 0, nullptr, 0, w.now) == KILN_OK);
    const auto back = w.draw(8000);
    assert(!back.hidden && w.game.bodies[8000].model == kArmour && !w.game.held);
    // a swap that waits while the creature gets hidden gives its reference back
    assert(w.set(1, 8000, kBlack) == KILN_OK);
    w.game.loading.insert(kBlack.lo);
    w.draw(8000);
    assert(w.game.held == 1);
    assert(w.hide.replace(2, 3, 11, &hidden, 1, w.now) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    assert(!w.game.held && w.game.acquired == w.game.released);
}

void arachnophobia_wins_both_ways() {
    World w;
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    // on: the game hands its stand-in and removes the body; Kiln has no row for it
    w.own = kSpiderStandIn;
    w.game.bodies[8000] = Body{};
    const auto on = w.draw(8000);
    assert(on.argument == kSpiderStandIn && !on.jumps && w.game.bodies[8000].model == kSpiderStandIn);
    // off: the body goes again and the chosen model is back in the same pass
    w.own = kHorse;
    w.game.bodies[8000] = Body{};
    assert(w.draw(8000).argument == kArmour && w.game.bodies[8000].model == kArmour);
}

void a_model_that_does_not_load_is_refused_once() {
    World w;
    give_body(w);
    w.game.loading.insert(kArmour.lo);
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.now += 30s;  // a hitch or a loading screen is not ten seconds of loading
    w.draw(8000);
    w.run(8000, 9s);
    assert(w.seen(8000).state == kcm::kLoading && w.game.held == 1 && w.game.acquired == 1);
    w.run(8000, 2s);
    assert(w.seen(8000).state == kcm::kRefused && w.seen(8000).reason == kcm::kNotLoaded && !w.game.held);
    for (int i = 0; i < 5; ++i) assert(!w.draw(8000).jumps);
    assert(w.game.acquired == 1 && w.game.released == 1 && w.game.bodies[8000].model == kHorse);
    // setting it again (another model) tries again
    assert(w.set(1, 8000, kBlack) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    assert(w.seen(8000).state == kcm::kChosen && w.seen(8000).drawn == kBlack);

    // a load error says so at once; a new body that cannot load goes back to the own model
    World v;
    v.game.broken.insert(kArmour.lo);
    assert(v.set(1, 8000, kArmour) == KILN_OK);
    v.draw(8000);
    v.draw(8000);
    assert(v.seen(8000).state == kcm::kRefused && v.seen(8000).reason == kcm::kLoadFailed);
    assert(v.draw(8000).jumps == 1 && v.game.bodies[8000].model == kHorse);
    v.draw(8000);
    assert(v.seen(8000).state == kcm::kRefused && v.seen(8000).drawn == kHorse && !v.game.held);
}

void every_reference_is_given_back_once() {
    for (int how = 0; how < 4; ++how) {
        World w;
        give_body(w);
        w.game.loading.insert(kArmour.lo);
        assert(w.set(1, 8000, kArmour) == KILN_OK);
        w.draw(8000);
        assert(w.game.held == 1);
        if (how == 0) w.table.retire(1);                                                  // the mod stops
        if (how == 1) assert(w.table.set(1, nullptr, 0, kcm::kReplace | kcm::kDrop) == KILN_OK);  // world change
        if (how == 2) assert(w.clear(1, 8000) == KILN_OK);
        if (how == 3) w.game.templates.erase(8000);                                      // the creature disappears
        w.own = kBlack;
        w.run(9000, 2s);  // the program goes on, on other creatures
        assert(!w.game.held && w.game.acquired == 1 && w.game.released == 1);
    }
    // the creature comes back while still loading: a new reference, given back too
    World w;
    give_body(w);
    w.game.loading.insert(kArmour.lo);
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.own = kBlack;
    w.run(9000, 2s);
    assert(!w.game.held);
    w.own = kHorse;
    w.draw(8000);
    assert(w.game.held == 1 && w.seen(8000).state == kcm::kLoading);  // the 10 s start again
    w.game.loading.clear();
    w.draw(8000);
    w.draw(8000);
    assert(!w.game.held && w.game.acquired == 2 && w.game.released == 2);
}

void a_jump_that_removes_nothing_does_not_loop() {
    World w;
    give_body(w);
    w.game.destroys = false;
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    assert(w.draw(8000).jumps == 1);
    for (int i = 0; i < 3; ++i) assert(!w.draw(8000).jumps);
    assert(w.seen(8000).state == kcm::kRefused && w.seen(8000).reason == kcm::kNotSwapped && !w.game.held);
}

void without_the_loading_fields_the_swap_is_at_once() {
    World w;
    give_body(w);
    w.game.waits = false;
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    assert(w.draw(8000).jumps == 1 && w.game.bodies[8000].model == kArmour);
    w.draw(8000);
    assert(!w.game.acquired && w.seen(8000).state == kcm::kChosen);
}

void the_newest_mod_wins_and_the_older_comes_back() {
    World w;
    assert(w.set(1, 8000, kArmour) == KILN_OK && w.set(2, 8000, kBlack) == KILN_OK);
    assert(w.draw(8000).argument == kBlack);
    w.draw(8000);
    w.table.retire(2);
    assert(w.draw(8000).jumps == 1 && w.game.bodies[8000].model == kArmour);
    w.draw(8000);
    w.table.retire(1);
    assert(w.draw(8000).jumps == 1 && w.game.bodies[8000].model == kHorse);
    w.draw(8000);
    assert(!w.row(8000) && !w.table.wanted() && !w.game.held);
}

// The tick thread takes the row away (or changes it) while the tap is in the middle of that creature.
void a_row_that_goes_in_the_middle_of_a_step_leaves_nothing_behind() {
    {
        World w;  // no body yet: the game must not make one with a model nobody chooses any more
        assert(w.set(1, 8000, kArmour) == KILN_OK);
        w.game.meanwhile = [&] { assert(w.clear(1, 8000) == KILN_OK); };
        assert(w.draw(8000).argument == kHorse && w.game.bodies[8000].model == kHorse);
        assert(!w.row(8000) && !w.table.wanted());
    }
    {
        World w;  // a body: no swap for a row that is gone, and the reference goes back
        give_body(w);
        assert(w.set(1, 8000, kArmour) == KILN_OK);
        w.game.meanwhile = [&] { assert(w.clear(1, 8000) == KILN_OK); };
        assert(!w.draw(8000).jumps && w.game.bodies[8000].model == kHorse && !w.row(8000));
        w.draw(8000);
        assert(!w.game.held && w.game.acquired == w.game.released && !w.table.wanted());
    }
    {
        World w;  // changed instead: the new one is drawn in the end
        assert(w.set(1, 8000, kArmour) == KILN_OK);
        w.game.meanwhile = [&] { assert(w.set(1, 8000, kBlack) == KILN_OK); };
        for (int i = 0; i < 4; ++i) w.draw(8000);
        assert(w.game.bodies[8000].model == kBlack && w.seen(8000).state == kcm::kChosen && !w.game.held);
    }
}

// Under ThreadSanitizer: a tick thread changes rows while the program draws.
void rows_change_while_the_program_draws() {
    World w;
    give_body(w);
    std::thread tick([&] {
        for (int i = 0; i < 2000; ++i) {
            assert(w.set(1, 8000, i % 3 ? kArmour : kBlack) == KILN_OK);
            if (i % 2) assert(w.clear(1, 8000) == KILN_OK);
            kcm::Seen s{};
            (void)w.table.query(8000, &s);
        }
        assert(w.clear(1, 8000) == KILN_OK);
    });
    for (int i = 0; i < 4000; ++i) w.draw(8000);
    tick.join();
    for (int i = 0; i < 4; ++i) w.draw(8000);
    assert(w.game.bodies[8000].model == kHorse && !w.game.held && w.game.acquired == w.game.released);
    assert(!w.row(8000) && !w.table.wanted());
}

void a_revert_ends_when_another_creature_has_the_id() {
    World w;
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.draw(8000);
    w.draw(8000);
    assert(w.clear(1, 8000) == KILN_OK && w.row(8000));
    w.game.templates[8000] = kCowTemplate;
    w.own = kBlack;
    w.run(9000, 2s);
    assert(!w.row(8000) && !w.table.wanted());
}

void a_row_refused_when_set_changes_nothing() {
    World w;
    give_body(w);
    assert(w.set(1, 8000, kArmour, kcm::kSkeleton) == KILN_OK);
    assert(w.seen(8000).state == kcm::kRefused && w.seen(8000).reason == kcm::kSkeleton);
    for (int i = 0; i < 3; ++i) assert(!w.draw(8000).jumps);
    assert(w.game.bodies[8000].model == kHorse && !w.game.acquired);
}

void replace_makes_the_table_exactly_the_rows_and_the_table_is_bounded() {
    World w;
    assert(w.set(1, 8000, kArmour) == KILN_OK && w.set(1, 8001, kArmour) == KILN_OK);
    assert(w.set(1, 8001, kBlack, 0, kcm::kReplace) == KILN_OK);
    assert(!w.row(8000) && w.seen(8001).state == kcm::kLoading);
    std::vector<kcm::Row> many;
    for (uint32_t i = 0; i < kcm::kMaxCreatures; ++i) many.push_back({20000 + i, kHorseTemplate, kArmour, kHorse, 0});
    assert(w.table.set(1, many.data(), static_cast<uint32_t>(many.size()), 0) == KILN_ERR_BUFFER_TOO_SMALL);
    assert(!w.row(20000));  // nothing of a refused batch is applied
    // a full table can be replaced by another full one: the old rows don't count
    assert(w.table.set(1, many.data(), static_cast<uint32_t>(many.size()), kcm::kReplace) == KILN_OK && !w.row(8001));
    for (auto& r : many) r.entity += 10000;
    assert(w.table.set(1, many.data(), static_cast<uint32_t>(many.size()), kcm::kReplace) == KILN_OK);
    assert(!w.row(20000) && w.row(30000));
}

}  // namespace

int main() {
    nothing_chosen_touches_nothing();
    a_new_body_is_made_with_the_chosen_model();
    a_live_body_changes_only_once_the_new_model_is_loaded();
    back_to_the_own_model();
    hidden_wins_and_hiding_still_matches();
    arachnophobia_wins_both_ways();
    a_model_that_does_not_load_is_refused_once();
    every_reference_is_given_back_once();
    a_jump_that_removes_nothing_does_not_loop();
    without_the_loading_fields_the_swap_is_at_once();
    the_newest_mod_wins_and_the_older_comes_back();
    a_row_that_goes_in_the_middle_of_a_step_leaves_nothing_behind();
    rows_change_while_the_program_draws();
    a_revert_ends_when_another_creature_has_the_id();
    a_row_refused_when_set_changes_nothing();
    replace_makes_the_table_exactly_the_rows_and_the_table_is_bounded();
    std::puts("creature-model: PASS");
}
