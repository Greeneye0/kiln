// SPDX-License-Identifier: MIT
// Parts in mods' places without the game (body_places_core.h): which variant a character gets, when a part is hidden, and
// what is called from one step to the next. `--threads-only` runs the part ThreadSanitizer is for.
#include "body_places_core.h"

#include <cstdio>
#include <set>
#include <string>
#include <thread>

using namespace kpl;

static int failures = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            ++failures;                                             \
        }                                                           \
    } while (0)
#define CHECK_CALLS(game, want)                                                                        \
    do {                                                                                               \
        const std::string got = (game).take();                                                         \
        if (got != std::string(want)) {                                                                \
            std::printf("FAIL %s:%d calls\n  got  %s\n  want %s\n", __FILE__, __LINE__, got.c_str(), \
                        std::string(want).c_str());                                                    \
            ++failures;                                                                                \
        }                                                                                              \
    } while (0)

// A game that records what is asked of it. Models are told apart by their low half. Its poses keep their instances in the
// game's intrusive list (client 27410447: bind 0x114220, remove 0x111760, a pose's teardown 0x1096e0): a teardown leaves the
// instances linked to each other, and bind neither unlinks an instance of a dead pose nor clears its links.
struct Fake {
    struct Instance {
        uint32_t pose = 0, next = 0, prev = 0;
    };
    struct Pose {
        uint32_t head = 0, tail = 0, count = 0;
    };
    std::map<uint32_t, Instance> instances;
    std::map<uint32_t, Pose> alive;  // by pose handle; a released handle never comes back
    std::string calls;
    std::map<uint64_t, int> refs;
    std::set<uint32_t> live;
    std::set<uint64_t> loading, broken, unknown;
    std::map<uint64_t, uint32_t> poses;  // (entity << 32) | set
    std::map<uint32_t, uint64_t> items;  // item -> model, for defs that name none
    uint32_t next = 1;
    bool full = false;
    int makes = 1000;  // new instances still allowed
    int asked = 0;     // acquire calls

    void say(const std::string& s) { calls += calls.empty() ? s : " " + s; }
    std::string take() {
        std::string s;
        s.swap(calls);
        return s;
    }
    static std::string n(uint64_t v) { return std::to_string(v); }

    const void* acquire(const Guid& g) {
        ++asked;
        if (unknown.count(g.lo)) return nullptr;
        ++refs[g.lo];
        return reinterpret_cast<const void*>(static_cast<uintptr_t>(g.lo));
    }
    void release(const void* m) {
        const uint64_t id = reinterpret_cast<uintptr_t>(m);
        CHECK(refs[id] > 0);
        --refs[id];
    }
    bool ready(const void* m, bool* failed) {
        const uint64_t id = reinterpret_cast<uintptr_t>(m);
        if (broken.count(id)) *failed = true;
        return !broken.count(id) && !loading.count(id);
    }
    bool may_make() { return makes > 0; }
    bool has_joint = false;
    int joint_reads = 0;
    Transform made{}, moved{};
    bool joint(uint32_t pose, uint32_t joint, float* matrix) {
        ++joint_reads;
        if (!has_joint || pose != 7 || joint != 15) return false;
        matrix[0] = matrix[5] = matrix[10] = matrix[15] = 1;
        matrix[13] = 2;
        return true;
    }
    uint32_t create(const Guid& g, const void* at) {
        if (at) std::memcpy(&made, at, sizeof made);
        --makes;
        if (full) {
            say("full");
            return 0;
        }
        say("create:" + n(g.lo));
        live.insert(next);
        instances[next] = {};
        return next++;
    }
    void remove(uint32_t h) {
        CHECK(live.erase(h) == 1);
        unlink(h);
        instances.erase(h);
        say("remove:" + n(h));
    }
    void unlink(uint32_t h) {
        Instance& i = instances.at(h);
        const auto p = alive.find(i.pose);
        if (p == alive.end()) return;  // the pose is gone: the game leaves the links as they are
        (i.prev ? instances.at(i.prev).next : p->second.head) = i.next;
        (i.next ? instances.at(i.next).prev : p->second.tail) = i.prev;
        --p->second.count;
        i.next = i.prev = 0;
    }
    void bind(uint32_t h, uint32_t pose) {
        say("bind:" + n(h) + ":" + n(pose));
        unlink(h);
        Pose& p = alive[pose];
        if (p.tail) {
            instances.at(p.tail).next = h;
            instances.at(h).prev = p.tail;
        } else {
            p.head = h;
        }
        p.tail = h;
        ++p.count;
        instances.at(h).pose = pose;
    }
    void release_pose(uint32_t pose) { alive.erase(pose); }
    // What the render code does with every pose: walks the list until its end.
    void walk() const {
        for (const auto& [handle, p] : alive) {
            uint32_t met = 0;
            for (uint32_t h = p.head; h && met <= p.count; ++met) {
                const auto i = instances.find(h);
                CHECK(i != instances.end());
                h = i == instances.end() ? 0 : i->second.next;
            }
            CHECK(met == p.count);
        }
    }
    void place(uint32_t h, const void* at, bool teleport) {
        if (at) std::memcpy(&moved, at, sizeof moved);
        say((teleport ? "jump:" : "place:") + n(h));
    }
    void color(uint32_t h, uint32_t i, uint32_t v) { say("color:" + n(h) + ":" + n(i) + ":" + n(v)); }
    void gradient(uint32_t h, uint32_t t) { say("gradient:" + n(h) + ":" + n(t)); }
    void visible(uint32_t h, bool v) { say((v ? "show:" : "hide:") + n(h)); }
    uint32_t pose_for(uint32_t entity, uint32_t set) {
        const auto i = poses.find(uint64_t(entity) << 32 | set);
        return i == poses.end() ? 0 : i->second;
    }
    bool item_model(uint32_t item, uint32_t, Guid* out) {
        const auto i = items.find(item);
        if (i == items.end()) return false;
        *out = {i->second, 0};
        return true;
    }
    int held() const {
        int n = 0;
        for (const auto& [id, c] : refs) n += c;
        return n;
    }
};

static Guid model(uint64_t id) { return {id, 0}; }
static Def def(uint32_t item, uint32_t place, uint64_t id, uint32_t bone_set = 0) {
    Def d;
    d.item = item;
    d.place = place;
    d.models.push_back({0, model(id), bone_set});
    return d;
}
static Part part(uint32_t place, uint32_t item) {
    Part p;
    p.place = place;
    p.item = item;
    return p;
}
static Character character(uint32_t entity) {
    Character c;
    c.entity = entity;
    c.pose = 7;
    c.colors[0] = 10;
    c.colors[1] = 11;
    c.colors[2] = 12;
    return c;
}

struct World {
    Table table;
    Runner runner;
    Fake game;
    uint64_t step = 100;
    void run(const std::vector<Character>& met) {
        const auto plan = table.plan();
        runner.begin(++step, plan.get(), game);
        for (const Character& c : met) {
            const PlanEntity* e = plan ? plan->find(c.entity) : nullptr;
            if (e) runner.step(*e, c, game);
        }
        game.walk();
    }
    uint32_t state(uint32_t entity, size_t i = 0) {
        const auto rows = runner.seen(entity);
        return i < rows.size() ? rows[i].state : ~0u;
    }
};

static constexpr KilnOwner kA = 1, kB = 2;
// The first three colour calls of a new instance with the character's own colours.
static std::string own_colors(uint32_t h) {
    const std::string n = std::to_string(h);
    return "color:" + n + ":0:10 color:" + n + ":1:11 color:" + n + ":2:12";
}

static void variants() {
    const std::vector<Variant> m{{0, model(1), 0}, {1, model(2), 0}, {3, model(3), 0}};
    CHECK(choose(m, 0)->model == model(1));
    CHECK(choose(m, 1)->model == model(2));
    CHECK(choose(m, 2)->model == model(1));
    CHECK(choose(m, 3)->model == model(3));
    CHECK(choose(m, 7)->model == model(3));
    // two with as many fits: the one with Female, whichever was listed first
    const std::vector<Variant> a{{2, model(4), 0}, {1, model(5), 0}}, b{{1, model(5), 0}, {2, model(4), 0}};
    CHECK(choose(a, 3)->model == model(5));
    CHECK(choose(b, 3)->model == model(5));
    // neither with Female: the lowest number
    const std::vector<Variant> c{{4, model(6), 0}, {2, model(7), 0}}, d{{2, model(7), 0}, {4, model(6), 0}};
    CHECK(choose(c, 6)->model == model(7));
    CHECK(choose(d, 6)->model == model(7));
    CHECK(choose({{1, model(8), 0}}, 0) == nullptr);
    CHECK(choose({}, 0) == nullptr);
}

static void hidden_rules() {
    Def d;
    Character c = character(1);
    CHECK(!hidden(d, c));
    c.hide = kAllHidden;
    CHECK(hidden(d, c));
    c = character(1);
    d.hidden_with = 1u << 15;
    c.raw_hide = 1u << 14;
    CHECK(!hidden(d, c));
    c.raw_hide = 1u << 15;
    CHECK(hidden(d, c));
    d = {};
    c = character(1);
    d.hidden_by = 1u << 4;
    CHECK(!hidden(d, c));  // the slot is empty
    c.handles[4] = 9;
    CHECK(hidden(d, c));
    c.hide = 1u << 4;  // what is in the slot is not drawn itself
    CHECK(!hidden(d, c));
    d = {};
    c = character(1);
    d.hidden_for = 4;
    c.blend = 2;
    CHECK(!hidden(d, c));
    c.blend = 6;
    CHECK(hidden(d, c));
    d = {};
    c = character(1);
    c.own_first_person = true;
    CHECK(!hidden(d, c));
    d.flags = kNotFirstPerson;
    CHECK(hidden(d, c));
    c.own_first_person = false;
    CHECK(!hidden(d, c));
}

static void steps() {
    World w;
    CHECK(w.table.set_defs(kA, {def(100, 5, 1)}) == KILN_OK);
    CHECK(!w.table.wanted());
    CHECK(w.table.set_entity(kA, 1, {part(5, 100)}, {}) == KILN_OK);
    CHECK(w.table.wanted() && !w.table.masks_wanted());
    Character c = character(1);
    w.run({c});
    CHECK_CALLS(w.game, "create:1 bind:1:7 place:1 " + own_colors(1) + " show:1");
    CHECK(w.state(1) == kDrawn);
    CHECK(w.game.held() == 0);  // the instance holds the model itself
    // nothing changed: only the transform, and a teleport in its place
    w.run({c});
    CHECK_CALLS(w.game, "place:1");
    c.teleport = true;
    w.run({c});
    CHECK_CALLS(w.game, "jump:1");
    c.teleport = false;
    // another pose handle: a new instance, as the game does with its own (an instance is never bound twice)
    w.game.release_pose(7);
    c.pose = 8;
    w.run({c});
    CHECK_CALLS(w.game, "remove:1 create:1 bind:2:8 place:2 " + own_colors(2) + " show:2");
    CHECK(w.game.held() == 0);
    // one colour of the character's changes
    c.colors[1] = 40;
    w.run({c});
    CHECK_CALLS(w.game, "place:2 color:2:1:40");
    // hidden and shown again
    c.hide = kAllHidden;
    w.run({c});
    CHECK_CALLS(w.game, "place:2 hide:2");
    CHECK(w.state(1) == kHidden);
    c.hide = 0;
    w.run({c});
    CHECK_CALLS(w.game, "place:2 show:2");
    // the part's own colour 0 in place of the character's
    Part p = part(5, 100);
    p.flags = 1;
    p.color0 = 99;
    CHECK(w.table.set_entity(kA, 1, {p}, {}) == KILN_OK);
    w.run({c});
    CHECK_CALLS(w.game, "place:2 color:2:0:99");
    // the character is not met in a step: taken off in the next one
    w.run({});
    CHECK_CALLS(w.game, "");
    w.run({});
    CHECK_CALLS(w.game, "remove:2");
    CHECK(w.runner.seen(1).empty() && w.game.live.empty() && w.runner.instances() == 0);
    // and made anew when it is back
    w.run({c});
    CHECK_CALLS(w.game, "create:1 bind:3:8 place:3 color:3:0:99 color:3:1:40 color:3:2:12 show:3");
    // an emptied list takes it off without the character being met
    CHECK(w.table.set_entity(kA, 1, {}, {}) == KILN_OK);
    CHECK(!w.table.wanted());
    w.run({});
    CHECK_CALLS(w.game, "remove:3");
}

static void gradients() {
    World w;
    Def hair = def(100, 5, 1);
    hair.flags = kHairGradient;
    Def beard = def(101, 6, 2);
    beard.flags = kBeardGradient;
    w.table.set_defs(kA, {hair, beard});
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 101)}, {});
    Character c = character(1);
    c.hair_gradient = 31;
    c.beard_gradient = 32;
    w.run({c});
    CHECK_CALLS(w.game, "create:1 bind:1:7 place:1 " + own_colors(1) + " gradient:1:31 show:1 create:2 bind:2:7 place:2 " +
                            own_colors(2) + " gradient:2:32 show:2");
    c.hair_gradient = 33;
    w.run({c});
    CHECK_CALLS(w.game, "place:1 gradient:1:33 place:2");
    // switching to a def without a gradient on the same model clears the bound gradient back to 0
    Def plain = def(102, 5, 1);
    w.table.set_defs(kA, {hair, beard, plain});
    w.table.set_entity(kA, 1, {part(5, 102), part(6, 101)}, {});
    w.run({c});
    CHECK_CALLS(w.game, "place:1 gradient:1:0 place:2");
}

static void wing_turn() {
    Transform source{}, result{};
    source.xyz[0] = 4711;
    CHECK(turn_wing(source, {0,0,1,0}, result));
    CHECK(result.turn.z == -1 && source.turn.z == 0);
    CHECK(result.xyz[0] == 4711 && result.scale.y == 1);
    source.turn = {0,0,1,0};
    CHECK(turn_wing(source, {0,0,1,0}, result));
    CHECK(result.xyz[1] < -(int64_t{4} << 32) && !source.xyz[1]);
    CHECK(!turn_wing(source, {0,0,0,0}, result));
}

static void rigid_item_in_a_place() {
    World w;
    Character c = character(1);
    Transform at{};
    c.transform = &at;
    w.run({c});
    CHECK(!w.table.wanted() && !w.game.joint_reads && !w.game.asked);
    // No item definition or player pose binding. A weapon has its own mesh.
    Part bow = part(5, 101);
    bow.rigid = {model(9), 15, {1, 0, 0}, {0, 0, 1, 0}, 0.5f};
    w.table.set_entity(kA, 1, {bow}, {});
    w.run({c});
    CHECK(w.state(1) == kNoPose && !w.game.asked && w.game.live.empty());
    w.game.has_joint = true;
    w.game.loading = {9};
    w.run({c});
    CHECK(w.state(1) == kNotLoaded && w.game.live.empty());
    w.game.loading.clear();
    w.run({c});
    CHECK_CALLS(w.game, "create:9 hide:1 jump:1 show:1");
    CHECK(w.game.made.xyz[0] == (int64_t{1} << 32) && w.game.made.xyz[1] == (int64_t{2} << 32));
    CHECK(w.game.made.turn.z == 1 && w.game.made.scale.y == 0.5f && w.state(1) == kDrawn);
    bow.rigid.scale = 2;
    w.table.set_entity(kA, 1, {bow}, {});
    w.run({c});
    CHECK_CALLS(w.game, "place:1");
    CHECK(w.game.moved.scale.x == 2 && at.scale.x == 1 && w.game.alive.empty());
    bow.flags = 7;
    bow.color0 = 0xff123456;
    w.table.set_entity(kA, 1, {bow}, {});
    w.run({c});
    w.game.take();
    bow.flags = 0;
    w.table.set_entity(kA, 1, {bow}, {});
    w.run({c});
    CHECK(w.game.take().find("remove:1") != std::string::npos); // the last dye must not stick to an undyed swap
    // No old model at the new place while the new weapon is loading.
    bow.rigid.model = model(10);
    w.game.loading = {10};
    w.table.set_entity(kA, 1, {bow}, {});
    w.run({c});
    CHECK(w.game.live.empty() && w.game.held() == 1);
    w.table.set_entity(kA, 1, {}, {});
    w.run({c});
    CHECK(!w.game.held() && !w.table.wanted());
}

static void places_and_changes() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1), def(101, 5, 2), def(102, 6, 3)});
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 102)}, {});
    Character c = character(1);
    w.run({c});
    w.game.take();
    CHECK(w.game.live.size() == 2);
    // a place emptied: only its instance goes
    w.table.set_entity(kA, 1, {part(6, 102)}, {});
    w.run({c});
    CHECK_CALLS(w.game, "remove:1 place:2");
    // another item in a place: the old model stays until the new one is loaded
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 102)}, {});
    w.run({c});
    w.game.take();
    w.game.loading = {2};
    w.table.set_entity(kA, 1, {part(5, 101), part(6, 102)}, {});
    w.run({c});
    CHECK_CALLS(w.game, "place:3 place:2");
    CHECK(w.state(1, 0) == kNotLoaded && w.state(1, 1) == kDrawn && w.game.held() == 1);
    w.game.loading.clear();
    w.run({c});
    CHECK_CALLS(w.game, "create:2 remove:3 bind:4:7 place:4 " + own_colors(4) + " show:4 place:2");
    CHECK(w.game.held() == 0 && w.game.live.size() == 2);
    // asked back before it loaded: the reference is given back, the instance stays
    w.game.loading = {1};
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 102)}, {});
    w.run({c});
    CHECK(w.game.held() == 1);
    w.table.set_entity(kA, 1, {part(5, 101), part(6, 102)}, {});
    w.run({c});
    CHECK(w.game.held() == 0 && w.game.live.count(4) == 1);
    w.game.take();
    // everything off when the last list goes
    w.runner.drop_all(w.game);
    CHECK(w.game.live.empty() && w.game.held() == 0 && w.runner.seen(1).empty());
    // step 0 must still begin() cleanly (step_ starts at 0)
    World z;
    z.table.set_defs(kA, {def(100, 5, 1)});
    z.table.set_entity(kA, 1, {part(5, 100)}, {});
    const auto plan = z.table.plan();
    CHECK(!z.runner.begun(0));
    z.runner.begin(0, plan.get(), z.game);
    CHECK(z.runner.begun(0));
    z.runner.step(*plan->find(1), character(1), z.game);
    CHECK(z.state(1) == kDrawn);
}

static void loading() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1)});
    w.table.set_entity(kA, 1, {part(5, 100)}, {});
    w.game.loading = {1};
    const Character c = character(1);
    w.run({c});
    w.run({c});
    CHECK_CALLS(w.game, "");
    CHECK(w.state(1) == kNotLoaded && w.game.held() == 1);
    w.game.loading.clear();
    w.run({c});
    CHECK_CALLS(w.game, "create:1 bind:1:7 place:1 " + own_colors(1) + " show:1");

    // a model that does not load is given back and tried again, less and less often: whoever asked for the part asked once
    World bad;
    bad.table.set_defs(kA, {def(100, 5, 1)});
    bad.table.set_entity(kA, 1, {part(5, 100)}, {});
    bad.game.broken = {1};
    uint64_t at = 0, last = 0;
    std::vector<uint64_t> tries;  // the steps from one try to the next
    for (int had = 0; at < 4 * kMaxRetrySteps; had = bad.game.asked) {
        ++at;
        bad.run({c});
        CHECK(bad.state(1) == kNotLoaded && bad.game.held() == 0);
        if (bad.game.asked == had) continue;
        if (last) tries.push_back(at - last);
        last = at;
    }
    CHECK_CALLS(bad.game, "");
    CHECK((tries == std::vector<uint64_t>{60, 120, 240, 480, 960, 1920, 3840, 3840, 3840}));
    bad.game.broken.clear();
    for (uint64_t i = 0; i < kMaxRetrySteps && bad.state(1) != kDrawn; ++i) bad.run({c});
    CHECK_CALLS(bad.game, "create:1 bind:1:7 place:1 " + own_colors(1) + " show:1");
    CHECK(bad.state(1) == kDrawn && bad.game.held() == 0);

    // the part goes and comes back (the character is away for a step): the next failure waits the short time again
    bad.game.broken = {1};
    bad.run({});
    bad.run({c});
    CHECK(bad.state(1) == kNotLoaded);
    bad.game.broken.clear();
    for (uint64_t i = 1; i < kRetrySteps; ++i) bad.run({c});
    CHECK(bad.state(1) == kNotLoaded);
    bad.run({c});
    CHECK(bad.state(1) == kDrawn);

    // another part, or the mod loaded again: at once
    World other;
    other.table.set_defs(kA, {def(100, 5, 1), def(101, 5, 2)});
    other.table.set_entity(kA, 1, {part(5, 100)}, {});
    other.game.broken = {1};
    other.run({c});
    other.table.set_entity(kA, 1, {part(5, 101)}, {});
    other.run({c});
    CHECK(other.state(1) == kDrawn);
    other.table.set_entity(kA, 1, {part(5, 100)}, {});
    other.run({c});
    CHECK(other.state(1) == kNotLoaded && other.game.live.size() == 0);
    other.game.broken.clear();
    other.runner.try_again();
    other.run({c});
    CHECK(other.state(1) == kDrawn);

    // one that takes long (the game's loader is busy after a far teleport): called missing after kLoadSteps, its load goes on,
    // and it is drawn in the step in which it is there
    World slow;
    slow.table.set_defs(kA, {def(100, 5, 1)});
    slow.table.set_entity(kA, 1, {part(5, 100)}, {});
    slow.game.loading = {1};
    for (uint64_t i = 0; i <= kLoadSteps; ++i) slow.run({c});
    CHECK(!slow.runner.seen(1)[0].failed);
    slow.run({c});
    CHECK(slow.runner.seen(1)[0].failed);
    for (uint64_t i = 0; i < 10 * kLoadSteps; ++i) slow.run({c});
    CHECK(slow.game.held() == 1 && slow.game.asked == 1 && slow.state(1) == kNotLoaded);
    CHECK_CALLS(slow.game, "");
    slow.game.loading.clear();
    slow.run({c});
    CHECK_CALLS(slow.game, "create:1 bind:1:7 place:1 " + own_colors(1) + " show:1");
    CHECK(slow.state(1) == kDrawn && !slow.runner.seen(1)[0].failed && slow.game.held() == 0);

    // a model the game does not have (yet)
    World none;
    none.table.set_defs(kA, {def(100, 5, 1)});
    none.table.set_entity(kA, 1, {part(5, 100)}, {});
    none.game.unknown = {1};
    none.run({c});
    CHECK(none.state(1) == kNotLoaded && none.runner.seen(1)[0].failed);
    CHECK_CALLS(none.game, "");
    none.game.unknown.clear();
    for (uint64_t i = 0; i < kRetrySteps; ++i) none.run({c});
    CHECK(none.state(1) == kDrawn && none.game.held() == 0);
}

static void full_scene() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1)});
    w.table.set_entity(kA, 1, {part(5, 100)}, {});
    w.game.full = true;
    const Character c = character(1);
    w.run({c});
    CHECK_CALLS(w.game, "full");
    CHECK(w.state(1) == kSceneFull);
    for (uint64_t i = 1; i < kRetrySteps; ++i) w.run({c});
    CHECK_CALLS(w.game, "");
    CHECK(w.state(1) == kSceneFull);
    w.game.full = false;
    w.run({c});
    CHECK_CALLS(w.game, "create:1 bind:1:7 place:1 " + own_colors(1) + " show:1");
    CHECK(w.state(1) == kDrawn && w.game.held() == 0);
}

// A step makes only so many instances (the stage has a time budget): the rest wait for the next one, holding their model.
static void few_at_a_time() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1), def(101, 6, 2)});
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 101)}, {});
    w.game.makes = 1;
    w.run({character(1)});
    CHECK(w.game.live.size() == 1 && w.state(1, 0) == kDrawn && w.state(1, 1) == kNotLoaded && w.game.held() == 1);
    w.game.take();
    w.game.makes = 1;
    w.run({character(1)});
    CHECK(w.game.live.size() == 2 && w.game.held() == 0 && w.state(1, 1) == kDrawn);
}

static void poses() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1), def(101, 6, 2, 0xabcd)});
    w.table.set_entity(kA, 1, {part(6, 101)}, {});
    Character c = character(1);
    // no pose of the mod's bones yet: not drawn, nothing made
    w.run({c});
    CHECK_CALLS(w.game, "");
    CHECK(w.state(1) == kNoPose && w.runner.seen(1)[0].bone_set == 0xabcd && w.game.held() == 0);
    w.game.poses[uint64_t(1) << 32 | 0xabcd] = 50;
    w.run({c});
    CHECK_CALLS(w.game, "create:2 bind:1:50 place:1 " + own_colors(1) + " show:1");
    // the character's own pose changing is none of its business
    c.pose = 9;
    w.run({c});
    CHECK_CALLS(w.game, "place:1");
    // the pose moved (another buffer): a new instance
    w.game.release_pose(50);
    w.game.poses[uint64_t(1) << 32 | 0xabcd] = 51;
    w.run({c});
    CHECK_CALLS(w.game, "remove:1 create:2 bind:2:51 place:2 " + own_colors(2) + " show:2");
    w.game.poses.clear();
    w.run({c});
    CHECK_CALLS(w.game, "remove:2");
    CHECK(w.state(1) == kNoPose);
    // the player's own pose handle 0: the game draws nothing of the character, and neither does Kiln
    w.table.set_entity(kA, 1, {part(5, 100)}, {});
    c.pose = 0;
    w.run({c});
    CHECK_CALLS(w.game, "");
    CHECK(w.state(1) == kNoPose);

    // a change of bone set with a model that still loads takes the old instance off at once: it was weighted to the other
    // bones
    World two;
    two.table.set_defs(kA, {def(100, 5, 1), def(101, 5, 2, 0xabcd)});
    two.table.set_entity(kA, 1, {part(5, 100)}, {});
    two.run({character(1)});
    two.game.take();
    two.game.loading = {2};
    two.game.poses[uint64_t(1) << 32 | 0xabcd] = 50;
    two.table.set_entity(kA, 1, {part(5, 101)}, {});
    two.run({character(1)});
    CHECK_CALLS(two.game, "remove:1");
    CHECK(two.state(1) == kNotLoaded);
}

// Two parts on one pose, the pose replaced and the list in another order: the new pose's list of instances ends (Fake::walk
// after every step; two instances bound a second time are each other's next, and the game's render code never leaves them).
static void pose_replaced() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1), def(101, 6, 2), def(102, 7, 3)});
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 101)}, {});
    Character c = character(1);
    w.run({c});
    w.game.release_pose(7);
    c.pose = 8;
    w.table.set_entity(kA, 1, {part(6, 101), part(5, 100)}, {});
    w.run({c});
    CHECK(w.game.live.size() == 2 && w.game.held() == 0);
    // and with one of them gone at the same time, another new
    w.game.release_pose(8);
    c.pose = 9;
    w.table.set_entity(kA, 1, {part(7, 102), part(6, 101)}, {});
    w.run({c});
    CHECK(w.game.live.size() == 2 && w.state(1, 0) == kDrawn && w.state(1, 1) == kDrawn && w.game.held() == 0);
    // a model that has to load again meanwhile: nothing stands about without a pose
    w.game.release_pose(9);
    c.pose = 10;
    w.game.loading = {2};
    w.run({c});
    CHECK(w.game.live.size() == 1 && w.state(1, 1) == kNotLoaded);
    w.game.loading.clear();
    w.run({c});
    CHECK(w.game.live.size() == 2 && w.game.held() == 0);
}

// The next model does not load: the part that was there before goes, it isn't the one worn.
static void next_model_broken() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1), def(101, 5, 2)});
    w.table.set_entity(kA, 1, {part(5, 100)}, {});
    w.run({character(1)});
    w.game.broken = {2};
    w.table.set_entity(kA, 1, {part(5, 101)}, {});
    w.run({character(1)});
    w.run({character(1)});
    CHECK(w.game.live.empty() && w.state(1) == kNotLoaded && w.game.held() == 0);
    CHECK(w.runner.seen(1)[0].failed);
    // the mod was loaded again: tried once more
    w.game.broken.clear();
    w.runner.try_again();
    w.run({character(1)});
    CHECK(w.state(1) == kDrawn && !w.runner.seen(1)[0].failed);
}

// The slots a part hides are hidden while the part is there, not when its model is missing or something worn covers it.
static void hides_while_there() {
    constexpr uint32_t kHead = 1u << 0, kHair = 1u << 2;
    World w;
    Def head = def(100, 5, 1);
    head.hides = kHead;
    head.hidden_with = kHead;  // under a hood that hides the head
    w.table.set_defs(kA, {head});
    w.table.set_entity(kA, 1, {part(5, 100)}, {});
    CHECK(w.table.masks_wanted());
    Character c = character(1);
    w.game.loading = {1};
    w.run({c});
    CHECK(w.runner.hides(1) == 0);  // still loading: the game's head is drawn
    w.game.loading.clear();
    // its own `hides` does not cover it, step after step
    for (int i = 0; i < 3; ++i) {
        w.run({c});
        CHECK(w.state(1) == kDrawn && w.runner.hides(1) == kHead);
    }
    // a hood does: the hood hides the head itself
    c.raw_hide = kHead;
    w.run({c});
    CHECK(w.state(1) == kHidden && w.runner.hides(1) == 0);
    c.raw_hide = 0;
    // not in first person, and invisible: nobody looks at a hole, and the game's head stays off
    head.flags = kNotFirstPerson;
    w.table.set_defs(kA, {head});
    c.own_first_person = true;
    w.run({c});
    CHECK(w.state(1) == kHidden && w.runner.hides(1) == kHead);
    c.own_first_person = false;
    c.hide = kAllHidden;
    w.run({c});
    CHECK(w.state(1) == kHidden && w.runner.hides(1) == kHead);
    c.hide = 0;
    // the scene is full when the pose is replaced
    w.game.release_pose(7);
    c.pose = 8;
    w.game.full = true;
    w.run({c});
    CHECK(w.state(1) == kSceneFull && w.runner.hides(1) == 0);
    w.run({});
    w.run({});
    CHECK(w.runner.hides(1) == 0);

    // two parts: what another part hides covers a part that goes with that slot, whether or not both hide it
    World two;
    Def mask = def(101, 6, 2), braid = def(102, 7, 3);
    mask.hides = kHead | kHair;
    braid.hidden_with = kHair;
    two.table.set_defs(kA, {mask, braid});
    two.table.set_entity(kA, 1, {part(6, 101), part(7, 102)}, {});
    two.run({character(1)});
    CHECK(two.state(1, 0) == kDrawn && two.state(1, 1) == kHidden && two.runner.hides(1) == (kHead | kHair));
    braid.hides = kHair;
    two.table.set_defs(kA, {mask, braid});
    two.run({character(1)});
    CHECK(two.state(1, 0) == kDrawn && two.state(1, 1) == kHidden);
    two.table.set_entity(kA, 1, {part(7, 102)}, {});
    two.run({character(1)});
    CHECK(two.state(1, 0) == kDrawn && two.runner.hides(1) == kHair);
}

static void items_and_defs() {
    World w;
    w.table.set_entity(kA, 1, {part(5, 100)}, {});
    const Character c = character(1);
    w.run({c});
    CHECK(w.state(1) == kNotLoaded);  // no def
    CHECK_CALLS(w.game, "");
    Def d = def(100, 5, 0);  // no model: the item's own table
    w.table.set_defs(kA, {d});
    w.run({c});
    CHECK(w.state(1) == kUnavailable);
    w.game.items[100] = 4;
    w.run({c});
    CHECK_CALLS(w.game, "create:4 bind:1:7 place:1 " + own_colors(1) + " show:1");
    CHECK(w.runner.seen(1)[0].model == model(4));
    // the newest set of defs of all owners counts, and goes with its owner
    w.table.set_defs(kB, {def(100, 5, 8)});
    w.run({c});
    CHECK_CALLS(w.game, "create:8 remove:1 bind:2:7 place:2 " + own_colors(2) + " show:2");
    w.table.retire(kB);
    w.run({c});
    CHECK_CALLS(w.game, "create:4 remove:2 bind:3:7 place:3 " + own_colors(3) + " show:3");
    // no variant for this character
    Def female = def(100, 5, 9);
    female.models[0].fits = kFemale;
    w.table.set_defs(kA, {female});
    w.run({c});
    CHECK_CALLS(w.game, "remove:3");
    CHECK(w.state(1) == kUnavailable);
}

static void table() {
    Table t;
    Def d = def(100, 5, 1);
    d.hides = 1u << 3;
    d.adds_fits = 2;
    Def e = def(101, 6, 1);
    e.hides = 1u << 4;
    CHECK(t.set_defs(kA, {d, e}) == KILN_OK);
    CHECK(!t.masks_wanted());
    uint32_t hides = 0, fits = 0;
    CHECK(!t.masks(1, &hides, &fits));
    CHECK(t.set_entity(kA, 1, {part(5, 100), part(6, 101)}, {}) == KILN_OK);
    CHECK(t.masks_wanted() && t.masks(1, &hides, &fits) && hides == ((1u << 3) | (1u << 4)) && fits == 2);
    CHECK(!t.masks(2, &hides, &fits));
    // the newest list of a character counts, whoever set it
    CHECK(t.set_entity(kB, 1, {part(6, 101)}, {}) == KILN_OK);
    CHECK(t.masks(1, &hides, &fits) && hides == (1u << 4) && fits == 0);
    CHECK(t.set_entity(kB, 1, {}, {}) == KILN_OK);
    CHECK(t.masks(1, &hides, &fits) && fits == 2);
    // regions alone are a list too
    CHECK(t.set_entity(kB, 2, {}, {model(5)}) == KILN_OK);
    CHECK(t.plan()->find(2)->regions.size() == 1);
    t.retire(kB);
    CHECK(!t.plan()->find(2));
    t.retire(kA);
    CHECK(!t.wanted() && !t.masks_wanted() && !t.plan());
    CHECK(t.set_entity(0, 1, {}, {}) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t.set_entity(kA, 0, {part(5, 100)}, {}) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t.set_entity(kA, 1, std::vector<Part>(kMaxParts + 1), {}) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t.set_defs(0, {}) == KILN_ERR_INVALID_ARGUMENT);
    for (uint32_t i = 1; i <= kMaxEntities; ++i) CHECK(t.set_entity(kA, i, {part(5, 100)}, {}) == KILN_OK);
    CHECK(t.set_entity(kA, 5000, {part(5, 100)}, {}) == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(t.set_entity(kB, 7, {part(5, 100)}, {}) == KILN_OK);  // a character that has a row already
}

static void world_gone() {
    World w;
    w.table.set_defs(kA, {def(100, 5, 1), def(101, 6, 2)});
    w.table.set_entity(kA, 1, {part(5, 100), part(6, 101)}, {});
    w.game.loading = {2};
    w.run({character(1)});
    w.game.take();
    std::vector<const void*> kept;
    w.runner.world_gone([&](const void* m) { kept.push_back(m); });
    CHECK_CALLS(w.game, "");
    CHECK(kept.size() == 1 && w.runner.instances() == 0 && w.runner.seen(1).empty());
}

static void threads() {
    World w;
    std::atomic<bool> stop{false};
    std::thread setter([&] {
        for (uint32_t i = 0; !stop.load(); ++i) {
            Def d = def(100, 5, 1 + i % 3);
            d.hides = i & 1u;
            w.table.set_defs(kA, {d});
            w.table.set_entity(kA, 1 + i % 4, i % 5 ? std::vector<Part>{part(5, 100)} : std::vector<Part>{}, {});
        }
    });
    std::thread reader([&] {
        uint32_t hides = 0, fits = 0;
        while (!stop.load()) {
            w.table.masks(1, &hides, &fits);
            w.runner.seen(1);
            w.runner.hides(1);
        }
    });
    for (int i = 0; i < 3000; ++i) {
        w.run({character(1), character(2), character(3), character(4)});
        w.game.take();
    }
    stop.store(true);
    setter.join();
    reader.join();
    w.runner.drop_all(w.game);
    CHECK(w.game.live.empty() && w.game.held() == 0);
}

int main(int argc, char** argv) {
    if (argc > 1 && std::string(argv[1]) == "--threads-only") {
        threads();
    } else {
        variants();
        rigid_item_in_a_place();
        wing_turn();
        hidden_rules();
        steps();
        gradients();
        places_and_changes();
        loading();
        full_scene();
        few_at_a_time();
        poses();
        pose_replaced();
        next_model_broken();
        hides_while_there();
        items_and_defs();
        table();
        world_gone();
        threads();
    }
    if (failures) return 1;
    std::puts("body_places_test: ok");
    return 0;
}
