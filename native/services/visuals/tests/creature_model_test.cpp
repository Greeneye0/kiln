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
    int* active = &manager;
    bool waits = true, destroys = true, hidden = false;
    uint32_t next_handle = 1;
    std::function<void()> meanwhile;  // runs once in the middle of a step: another thread's set

    bool current(void* context, uint32_t* id) {
        assert(context == this);
        ++lookups;
        *id = drawing;
        return true;
    }
    kcm::Match match(uint32_t entity, const Guid& t) {
        if (!templates.count(entity)) return kcm::kAbsent;
        return templates[entity] == t ? kcm::kMatches : kcm::kOtherTemplate;
    }
    bool gone(uint32_t entity, const Guid& t) { return match(entity, t) != kcm::kMatches; }
    bool handle(void* stack, uint32_t* out) {
        assert(stack == &templates);
        *out = bodies[drawing].handle;
        return true;
    }
    void* models(void* frame) {
        assert(frame == &bodies);
        if (auto now = std::exchange(meanwhile, nullptr)) now();
        return active;
    }
    bool drawn(void* frame, uint32_t h, void** model, Guid* guid) {
        assert(frame == &bodies && h == bodies[drawing].handle);
        *guid = bodies[drawing].model;
        *model = guid;
        return true;
    }
    bool can_wait() { return waits; }
    kcm::Fit fits(const Guid& own, const Guid& model) {
        assert(own == kHorse && !(model == own));
        return fit;
    }
    kcm::Fit fits_piece(uint32_t entity, const Guid& own, const Guid& model) {
        assert(entity == drawing && own == kHorse && !(model == own));
        return fit;
    }
    kcm::Fit fit = kcm::kFits;
    bool ready(void* m, void* model, bool* failed) {
        assert(m == active);
        const Guid g = *static_cast<Guid*>(model);
        *failed = broken.count(g.lo) != 0;
        return !waits || (!loading.count(g.lo) && !*failed);
    }
    void* acquire(void* m, const Guid& g) {
        assert(m == active);
        ++acquired;
        ++held;
        pool.push_back(g);
        return &pool.back();
    }
    void release(void* m, void* model) {
        assert(m == active && model);
        ++released;
        --held;
        assert(held >= 0);
    }
    Guid target{};
    void* model_changed(const Guid& model) {
        target = model;
        return reinterpret_cast<void*>(kChanged);
    }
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

    int swaps = 0, refused = 0;
    bool full = false;  // the game makes no new body
    // A stage's pass over one creature in one world step, the create and remove done here.
    void pass(uint32_t entity, uint64_t step) {
        game.drawing = entity;
        struct {
            void* context;
            void* stackPtr;
            void* frameBase;
            void* nextIp;
            uint64_t modelLo, modelHi;
        } event{&game, &game.templates, &game.bodies, nullptr, 0, 0};
        table.visit(event, game, entity, step, now);
        if (event.nextIp && full) {
            ++refused;
        } else if (event.nextIp) {
            ++swaps;
            game.bodies[entity] = Body{game.next_handle++, game.target};
        }
        now += 16ms;
    }
    kcm::Counts counts(uint32_t entity) {
        kcm::Counts c{};
        const bool found = table.counts(entity, &c);
        assert(found);
        return c;
    }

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

// A creature drawn once: a stage swaps it, one pass after it first meets it, and only what is Kiln's to change. A model
// the game chose itself stays, and a creature the drawing program met in a step is not a stage's in that step.
void a_stage_changes_only_what_is_kilns_and_not_the_taps() {
    World w;
    w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.pass(8000, 1);
    w.pass(8000, 1);  // the second stage in the same step
    assert(!w.swaps && w.counts(8000)[kcm::kStageVisit] == 1 && !w.game.acquired);
    w.pass(8000, 2);
    assert(w.swaps == 1 && w.game.bodies[8000].model == kArmour && w.seen(8000).state == kcm::kLoading);
    w.pass(8000, 3);
    assert(w.swaps == 1 && w.seen(8000).state == kcm::kChosen && !w.game.held);

    w.game.bodies[8000] = Body{w.game.next_handle++, kSpiderStandIn};  // arachnophobia: the game's own choice
    for (uint64_t step = 4; step < 10; ++step) w.pass(8000, step);
    assert(w.swaps == 1 && w.counts(8000)[kcm::kForeign] == 2);  // it only looks every few steps

    w.game.bodies[8000].model = kHorse;  // one of the five came to it: the drawing program meets it now
    const uint32_t passes = w.counts(8000)[kcm::kStageVisit];
    assert(w.draw(8000).jumps == 1 && w.counts(8000)[kcm::kTapVisit] == 2);  // the jump comes past again
    w.pass(8000, 10);
    w.pass(8000, 10);
    assert(w.swaps == 1 && w.counts(8000)[kcm::kStageVisit] == passes);
}

// The creature leaves the client world in the step after its swap, before a stage has seen the new body, and comes back
// with one the game made: that is no refused swap.
void a_creature_that_comes_back_is_changed_again() {
    World w;
    w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.pass(8000, 1);
    w.pass(8000, 2);
    assert(w.swaps == 1);
    w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
    w.pass(8000, 20);
    assert(w.swaps == 2 && w.game.bodies[8000].model == kArmour && !w.counts(8000)[kcm::kNotTaken]);
    w.pass(8000, 21);
    assert(w.seen(8000).state == kcm::kChosen && !w.game.held);
}

// A swap the game made no body for is tried again, a few times and not in every step, and refused in the end.
void a_swap_that_fails_is_tried_again() {
    for (const bool for_good : {false, true}) {
        World w;
        w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
        assert(w.set(1, 8000, kArmour) == KILN_OK);
        w.full = true;
        uint64_t step = 1;
        for (; step < 10; ++step) w.pass(8000, step);
        assert(w.refused == 1 && w.seen(8000).state == kcm::kLoading);
        w.full = for_good;
        for (; step < 1000; ++step) w.pass(8000, step);
        assert(w.seen(8000).state == (for_good ? kcm::kRefused : kcm::kChosen) && !w.game.held);
        assert(for_good ? !w.swaps && w.refused < 10 : w.swaps == 1);
        if (for_good) assert(w.seen(8000).reason == kcm::kNotSwapped);
    }
}

// A body that would never be drawn is not put in, whether the skeletons differ or can't be read.
void a_body_without_bones_is_not_put_in() {
    for (const kcm::Fit fit : {kcm::kOtherSkeleton, kcm::kUnreadable}) {
        World w;
        w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
        w.game.fit = fit;
        assert(w.set(1, 8000, kArmour) == KILN_OK);
        for (uint64_t step = 1; step < 20; ++step) w.pass(8000, step);
        assert(!w.swaps && !w.refused && !w.game.held && w.game.acquired == 1);
        assert(w.seen(8000).state == kcm::kRefused && w.seen(8000).reason == kcm::kSkeleton);
        assert(w.counts(8000)[fit == kcm::kOtherSkeleton ? kcm::kBones : kcm::kBonesUnread] == 1);
    }
}

// Two mods want the same creature: the newest wins, and when it goes the other's model comes back, through a stage too.
void two_mods_and_a_stage() {
    World w;
    w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
    assert(w.set(1, 8000, kArmour) == KILN_OK && w.set(2, 8000, kBlack) == KILN_OK);
    uint64_t step = 1;
    for (; step < 5; ++step) w.pass(8000, step);
    assert(w.swaps == 1 && w.game.bodies[8000].model == kBlack);
    w.table.retire(2);
    for (; step < 10; ++step) w.pass(8000, step);
    assert(w.swaps == 2 && w.game.bodies[8000].model == kArmour && w.seen(8000).state == kcm::kChosen);
    w.table.retire(1);
    for (; step < 15; ++step) w.pass(8000, step);
    assert(w.swaps == 3 && w.game.bodies[8000].model == kHorse && !w.row(8000) && !w.table.wanted() && !w.game.held);
}

// What the 5-second line is made of: each exit counted, from the row's last change.
void every_exit_is_counted() {
    World w;
    w.game.bodies[8000] = Body{};
    assert(w.set(1, 8000, kArmour) == KILN_OK);
    w.pass(8000, 1);
    w.pass(8000, 2);
    assert(w.counts(8000)[kcm::kNoBody] == 1);
    w.game.templates[8000] = kCowTemplate;
    w.pass(8000, 3);
    w.game.templates.erase(8000);
    w.pass(8000, 4);
    assert(w.counts(8000)[kcm::kTemplate] == 1 && w.counts(8000)[kcm::kNotHere] == 1);
    w.game.templates[8000] = kHorseTemplate;
    w.game.bodies[8000] = Body{w.game.next_handle++, kHorse};
    w.game.loading.insert(kArmour.lo);
    w.pass(8000, 5);
    assert(w.counts(8000)[kcm::kWaiting] == 1);
    w.game.loading.clear();
    w.full = true;
    for (uint64_t step = 6; step < 12; ++step) w.pass(8000, step);
    assert(w.refused == 1 && w.counts(8000)[kcm::kNotTaken] == 1);
    w.table.note(8000, kcm::kNotMade);
    w.table.note(9000, kcm::kNotMade);  // no row: nothing to count
    assert(w.counts(8000)[kcm::kNotMade] == 1);
    assert(w.set(1, 8000, kBlack) == KILN_OK);
    for (const uint32_t n : w.counts(8000)) assert(!n);
}

// Placed pieces: bodies the game draws once and never again, a table of their own.
struct Base : World {
    kcm::Table pieces{kcm::kPieces};
    uint64_t step = 0;
    int looked = 0;
    struct Event {
        void* context;
        void* stackPtr;
        void* frameBase;
        void* nextIp;
        uint64_t modelLo, modelHi;
    };

    explicit Base(uint32_t count) {
        for (uint32_t i = 0; i < count; ++i) {
            game.templates[100 + i] = kHorseTemplate;
            game.bodies[100 + i] = Body{game.next_handle++, kHorse};
        }
    }
    KilnResult choose(KilnOwner owner, uint32_t count, Guid model, uint32_t flags = 0) {
        std::vector<kcm::Row> rows;
        for (uint32_t i = 0; i < count; ++i) rows.push_back({100 + i, kHorseTemplate, model, kHorse, 0});
        return pieces.set(owner, rows.data(), count, flags);
    }
    void swap(Event& event, uint32_t entity) {
        if (!event.nextIp) return;
        if (full) {
            ++refused;
            return;
        }
        ++swaps;
        game.bodies[entity] = Body{game.next_handle++, game.target};
    }
    // The static stage: the game made the entity and drew it this moment.
    void enter(uint32_t entity, bool late = false) {
        game.templates[entity] = kHorseTemplate;
        game.bodies[entity] = Body{game.next_handle++, kHorse};
        game.drawing = entity;
        Event event{&game, &game.templates, &game.bodies, nullptr, 0, 0};
        pieces.meet(event, game, entity, late, now);
        swap(event, entity);
        pieces.flush();
    }
    void leave(uint32_t entity) {
        game.templates.erase(entity);
        game.bodies.erase(entity);
    }
    void steps(int n) {
        for (int i = 0; i < n; ++i, now += 16ms) {
            ++step;
            assert(pieces.new_step(step) && !pieces.new_step(step));
            Event before{&game, nullptr, &game.bodies, nullptr, 0, 0};
            pieces.tend(before, game, now);
            uint32_t entity = 0;
            for (bool more = pieces.begin_look(); more && pieces.next(&entity);) {
                ++looked;
                Event event{&game, nullptr, &game.bodies, nullptr, 0, 0};
                pieces.inspect(event, game, entity, [&](uint32_t id) -> void* {
                    game.drawing = id;
                    return &game.templates;
                }, now);
                swap(event, entity);
            }
            pieces.flush();
        }
    }
    bool all(uint32_t count, const Guid& model) {
        for (uint32_t i = 0; i < count; ++i)
            if (!(game.bodies[100 + i].model == model)) return false;
        return true;
    }
    kcm::Seen piece(uint32_t entity) {
        kcm::Seen s{};
        assert(pieces.query(entity, &s));
        return s;
    }
};

// A base with 300 shelves: a few looks in each step until all look as chosen, then none, and the same on the way back.
void a_base_changes_and_then_costs_nothing() {
    Base w(300);
    assert(w.choose(1, 300, kArmour) == KILN_OK);
    w.steps(1);
    assert(w.looked == int(kcm::kLookAtMost));
    w.steps(11);
    assert(w.swaps == 300 && w.all(300, kArmour) && !w.game.held && w.game.acquired == 300);
    for (uint32_t i = 0; i < 300; ++i) assert(w.piece(100 + i).state == kcm::kChosen);
    w.steps(6);  // the finished ones leave the list as it comes round
    assert(!w.pieces.open());
    w.looked = 0;
    w.steps(100);
    assert(!w.looked && w.swaps == 300);

    assert(w.choose(1, 1, kBlack) == KILN_OK);  // one shelf of the 300
    w.steps(4);
    assert(w.swaps == 301 && w.looked <= 3 && w.game.bodies[100].model == kBlack && w.game.bodies[101].model == kArmour);

    assert(w.pieces.set(1, nullptr, 0, kcm::kReplace) == KILN_OK);
    w.steps(20);
    assert(w.swaps == 601 && w.all(300, kHorse) && !w.pieces.wanted() && !w.game.held && !w.pieces.open());
}

// A piece that comes into the client world has the chosen model in the step the game draws it; one that has to wait for
// the model, or for its turn, keeps its own look until then.
void a_piece_that_comes_is_changed_at_once() {
    Base w(0);
    assert(w.choose(1, 3, kArmour) == KILN_OK);
    w.steps(3);
    assert(!w.pieces.open() && !w.game.acquired);  // none of them is here: no look
    w.enter(100);
    assert(w.swaps == 1 && w.game.bodies[100].model == kArmour);
    w.steps(3);
    assert(w.piece(100).state == kcm::kChosen && !w.pieces.open());
    w.enter(101, true);
    assert(w.swaps == 1 && w.game.bodies[101].model == kHorse);
    w.steps(2);
    assert(w.swaps == 2 && w.game.bodies[101].model == kArmour);
    w.game.loading.insert(kArmour.lo);
    w.enter(102);
    w.steps(5);
    assert(w.swaps == 2 && w.game.bodies[102].model == kHorse && w.piece(102).state == kcm::kLoading && w.game.held == 1);
    w.leave(102);  // gone while it waited: the reference goes back
    w.steps(10);
    assert(!w.game.held);
    w.game.loading.clear();
    w.enter(102);
    w.leave(100);
    w.enter(100);
    w.steps(3);
    assert(w.swaps == 4 && w.all(3, kArmour) && !w.game.held);
    w.leave(101);  // a row that goes while its piece is away
    assert(w.pieces.set(1, nullptr, 0, kcm::kReplace) == KILN_OK);
    w.steps(5);
    assert(w.swaps == 6 && w.game.bodies[100].model == kHorse && !w.pieces.wanted());
    w.enter(101);
    assert(w.swaps == 6);
}

// Never out of sight: a model that doesn't load, doesn't fit a posed piece or isn't taken leaves the piece as it is, and
// the state says why. Nothing looks at it after that.
void a_piece_that_cannot_change_keeps_its_look() {
    const auto refused = [](Base& w, uint32_t reason) {
        w.steps(1500);
        assert(!w.swaps && w.all(1, kHorse) && !w.game.held && !w.pieces.open());
        assert(w.piece(100).state == kcm::kRefused && w.piece(100).reason == reason);
        const int before = w.looked;
        w.steps(50);
        assert(w.looked == before);
    };
    {
        Base w(1);
        w.game.broken.insert(kArmour.lo);
        assert(w.choose(1, 1, kArmour) == KILN_OK);
        refused(w, kcm::kLoadFailed);
    }
    {
        Base w(1);
        w.game.loading.insert(kArmour.lo);
        assert(w.choose(1, 1, kArmour) == KILN_OK);
        refused(w, kcm::kNotLoaded);
    }
    for (const kcm::Fit fit : {kcm::kOtherSkeleton, kcm::kUnreadable}) {
        Base w(1);
        w.game.fit = fit;
        assert(w.choose(1, 1, kArmour) == KILN_OK);
        refused(w, kcm::kSkeleton);
        w.game.fit = kcm::kFits;  // another choice is a new try
        assert(w.choose(1, 1, kBlack) == KILN_OK);
        w.steps(5);
        assert(w.swaps == 1 && w.piece(100).state == kcm::kChosen);
    }
    {
        Base w(1);
        w.full = true;
        assert(w.choose(1, 1, kArmour) == KILN_OK);
        refused(w, kcm::kNotSwapped);
    }
    {
        Base w(1);  // the game drew another model than the template's own
        w.game.bodies[100].model = kSpiderStandIn;
        assert(w.choose(1, 1, kArmour) == KILN_OK);
        w.steps(100);
        assert(!w.swaps && w.piece(100).reason == kcm::kNotSwapped && !w.pieces.open());
    }
    {
        Base w(1);  // refused when it was set
        const kcm::Row row{100, kHorseTemplate, kArmour, {}, kcm::kNoOwnModel};
        assert(w.pieces.set(1, &row, 1, 0) == KILN_OK);
        w.steps(5);
        assert(w.piece(100).state == kcm::kRefused && !w.pieces.open() && !w.game.acquired);
    }
}

// Highlighted, a piece is the drawing program's for a while: its chosen body stays, and a change made meanwhile is the
// tap's. Hidden and shown again it gets its own body first, never one whose model may still be loading.
void a_highlighted_piece_stays_as_chosen() {
    Base w(1);
    assert(w.choose(1, 1, kArmour) == KILN_OK);
    w.steps(4);
    assert(w.swaps == 1 && !w.pieces.open());
    const auto draw = [&](bool hidden) {
        const int before = w.swaps;
        w.game.drawing = 100;
        Base::Event event{&w.game, &w.game.templates, &w.game.bodies, nullptr, kHorse.lo, kHorse.hi};
        w.pieces.apply(event, w.game, w.now);
        w.swap(event, 100);
        if (hidden) w.game.bodies[100] = Body{};
        else if (!w.game.bodies[100].handle) w.game.bodies[100] = Body{w.game.next_handle++, {event.modelLo, event.modelHi}};
        w.steps(1);
        return w.swaps - before;
    };
    const uint32_t body = w.game.bodies[100].handle;
    for (int i = 0; i < 5; ++i) assert(!draw(false) && w.game.bodies[100].handle == body);
    assert(w.choose(1, 1, kBlack) == KILN_OK);
    assert(draw(false) == 1 && w.game.bodies[100].model == kBlack && w.swaps == 2);
    draw(false);
    assert(w.piece(100).state == kcm::kChosen);
    draw(true);
    draw(true);
    assert(!w.game.bodies[100].handle);
    draw(false);
    assert(w.game.bodies[100].model == kHorse);
    for (int n = 0; n < 5; ++n) draw(false);
    assert(w.game.bodies[100].model == kBlack && w.swaps == 3);
}

void a_loading_piece_never_reuses_the_last_renderers_reference() {
    Base w(1);
    w.game.loading.insert(kArmour.lo);
    assert(w.choose(1, 1, kArmour) == KILN_OK);
    w.steps(1);
    assert(w.game.held == 1);
    int next_manager = 0;
    w.game.active = &next_manager;
    w.game.held = 0;  // the old renderer is gone
    w.game.loading.clear();
    w.steps(12);
    assert(w.game.acquired == 2 && w.game.released == 1 && !w.game.held);
    assert(w.all(1, kArmour));
}

void a_world_of_loading_pieces_releases_in_bounded_passes() {
    Base w(300);
    w.game.loading.insert(kArmour.lo);
    assert(w.choose(1, 300, kArmour) == KILN_OK);
    w.steps(8);
    assert(w.game.held == 300);
    w.pieces.clear();
    w.steps(1);
    assert(w.game.released > 0 && w.game.released <= static_cast<int>(kcm::kLookAtMost));
    w.steps(8);
    assert(!w.game.held && w.game.released == 300 && !w.pieces.wanted());
}

void a_revert_that_met_a_foreign_model_ends_when_the_piece_leaves() {
    Base w(1);
    assert(w.choose(1, 1, kArmour) == KILN_OK);
    w.steps(5);
    assert(w.all(1, kArmour));
    w.game.bodies[100].model = kSpiderStandIn;
    assert(w.pieces.set(1, nullptr, 0, kcm::kReplace) == KILN_OK);
    w.steps(100);
    assert(w.pieces.wanted() && !w.pieces.open() && w.all(1, kSpiderStandIn));
    w.leave(100);
    w.steps(100);
    assert(!w.pieces.wanted());
}

// 8192 pieces, and the creatures' table keeps its own bound.
void the_table_of_pieces_is_bounded() {
    Base w(0);
    assert(w.choose(1, kcm::kMaxPieces, kArmour) == KILN_OK);
    assert(w.choose(2, kcm::kMaxPieces, kBlack) == KILN_OK);  // the same pieces
    const kcm::Row more{99, kHorseTemplate, kArmour, kHorse, 0};
    assert(w.pieces.set(1, &more, 1, 0) == KILN_ERR_BUFFER_TOO_SMALL);
    assert(!w.table.wanted());
}

}  // namespace

int main() {
    a_base_changes_and_then_costs_nothing();
    a_piece_that_comes_is_changed_at_once();
    a_piece_that_cannot_change_keeps_its_look();
    a_highlighted_piece_stays_as_chosen();
    a_loading_piece_never_reuses_the_last_renderers_reference();
    a_world_of_loading_pieces_releases_in_bounded_passes();
    a_revert_that_met_a_foreign_model_ends_when_the_piece_leaves();
    the_table_of_pieces_is_bounded();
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
    a_stage_changes_only_what_is_kilns_and_not_the_taps();
    a_creature_that_comes_back_is_changed_again();
    a_swap_that_fails_is_tried_again();
    a_body_without_bones_is_not_put_in();
    two_mods_and_a_stage();
    every_exit_is_counted();
    std::puts("creature-model: PASS");
}
