// SPDX-License-Identifier: MIT
// kiln.content, host test: entering a joined world must not hold the game's main thread for seconds in one Kiln step
// (report KR-ZK2Q: one Pre of 2,233 ms; the game reads no message meanwhile and its 1 MiB store overflows). content.cpp's
// real pre() over packreload_test.cpp's fake game, with a made-up clock.
//  - a joined player's (CLIENT) world whose ready check took long: its content-ready callbacks run in the next step, all of them in
//    their order; between the two nobody sees the world as ready (status, every table call, the registry's report)
//  - a quick ready check: everything in its step, as before: a small mod list starts no slower
//  - a SERVER world (a dedicated server and a hosted world) never waits: the docs promise that OnReady and the data packs are
//    done before the game reads the save and before anybody joins, and items hang on it (Content.cs, content.md, gamedata.md)
//  - a world that stops, or is replaced by a server world, between the two steps: no callback for it; the next one calls every one once
//  - a subscriber gone or come between the two steps: not called, called once
#define KILN_JOIN_STEPS_TEST
#include "packreload_test.cpp"

#include <thread>

// on_world_event's route to the live fog (fog_live.cpp), which these cases' world stops do not look at
namespace kc {
void fog_client_event(uint32_t, uint32_t) {}
}  // namespace kc

namespace {

int64_t g_us = 0;                   // the made-up clock of a step's parts
constexpr int64_t kHeavyUs = 150'000, kLightUs = 2'000;
uint32_t g_pres = 0;                // pre() calls of the current case
uint32_t g_case_kind = KILN_WORLD_CLIENT;
int64_t g_build_us = 1'400'000;     // the ready check of a big mod list
int64_t test_now() { return g_us; }

// ---- what the callbacks see ----
struct Call {
    uint32_t step;
    std::string who;
    uint64_t generation;
    uint32_t reason;
    bool ready;      // t_status inside the callback
    uint32_t count;  // t_count inside the callback (a table call)
    bool worker;     // both, asked by a thread the callback started and waited for
};
std::vector<Call> g_calls;

bool status_ready() {
    KilnContentStatus s{};
    s.size = sizeof s;
    t_status(&s);
    return s.ready != 0;
}
// What a thread other than the world's sees: the registries (ready, and a table call answered) or nothing.
bool worker_sees_them() {
    bool sees = false;
    std::thread([&] { sees = status_ready() && t_count(KILN_CONTENT_ITEMS) == 1; }).join();
    return sees;
}
struct Sub {
    const char* name;
    int64_t cost;
    KilnOwner owner = 0;
    KilnHandle handle = 0;
};
void KILN_CALL on_ready_cb(uint64_t generation, uint32_t reason, void* user) {
    auto* s = static_cast<Sub*>(user);
    g_calls.push_back({g_pres, s->name, generation, reason, status_ready(), t_count(KILN_CONTENT_ITEMS), worker_sees_them()});
    g_us += s->cost;
}

uintptr_t KILN_CALL singleton(uintptr_t, KilnStr name) {
    return std::string(name.ptr, name.len) == "g38_items::ItemRegistry" ? 0x7000 : 0;
}

void items_registry() {
    g_us += g_build_us;
    Registry& items = reg(KILN_CONTENT_ITEMS);
    items.entries.clear(), items.by_id.clear(), items.by_name.clear(), items.by_lower.clear(), items.by_addr.clear();
    items.schema.fields.clear();
    items.kind = KILN_CONTENT_ITEMS;
    items.label = "items";
    items.available = true;
    Entry e;
    e.name = "Wood", e.id = fnv1a(e.name), e.addr = kWood;
    items.add(e);
}

void one_step() {
    ++g_pres;
    KilnTickInfo t{};
    t.size = sizeof t;
    t.step = 1000 + 4ull * g_pres;  // every step may try the ready check; never an owner probe's or a timing line's
    if (t.step % 25 == 0 || t.step % 250 == 0) t.step += 4;
    pre(&t, g_case_kind, 0x5000);
    pack_scan_wait();
}
// Steps until the registries are built (the step that built them is the last one made).
void until_built() {
    const size_t before = count_logged("registries ready at step");
    for (int i = 0; i < 20 && count_logged("registries ready at step") == before; ++i) one_step();
    check(count_logged("registries ready at step") == before + 1, "the ready check built the registries");
}

void reset_case(uint32_t kind, std::vector<Sub>& subs) {
    if (g_world.load() || g_ready.load()) {
        KilnWorldEvent ev{sizeof ev, KILN_WORLD_STOPPING, g_kind.load(), 1, 0x5000};
        on_world_event(&ev, nullptr);
    }
    {
        std::lock_guard lock(g_sub_mu);
        g_subs.clear();
    }
    g_calls.clear();
    g_pres = 0, g_us = 0, g_case_kind = kind;
    g_last_item_count = 0, g_stable = 0, g_first_step = 0;
    for (Sub& s : subs) t_subscribe_ready(s.owner, &on_ready_cb, &s, &s.handle);
}
std::string order() {
    std::string s;
    for (const Call& c : g_calls) s += c.who + "@" + std::to_string(c.step) + " ";
    return s;
}
// Every callback `names`, in that order, in the step made last, with the registries ready for it and for a thread it waits for.
void all_in_this_step(size_t from, const std::string& names, const char* text) {
    std::string got;
    bool here = true, sees = true;
    for (size_t i = from; i < g_calls.size(); ++i) {
        const Call& c = g_calls[i];
        got += c.who, here = here && c.step == g_pres, sees = sees && c.ready && c.count == 1 && c.worker;
    }
    check(got == names && here, std::string(text) + ": " + order());
    check(sees, std::string(text) + ": each sees the registries as ready, and so does a thread it waits for");
}
bool nobody_sees_it() {
    return !status_ready() && t_count(KILN_CONTENT_ITEMS) == 0 && t_field_count(KILN_CONTENT_ITEMS) == 0 && !worker_sees_them() &&
           t_reload_packs() == KILN_ERR_UNAVAILABLE;
}

void joined_world_waits_a_step() {
    std::printf("joined world: the callbacks run in the step after a long ready check\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    const size_t published = g_publishes;
    until_built();
    check(g_calls.empty(), "the step of the ready check calls no callback: " + order());
    check(nobody_sees_it(), "between the two steps nobody sees the world as ready, on any thread");
    check(g_publishes == published, "nor is the registry's report of the load out");
    one_step();
    all_in_this_step(0, "abc", "all of them in the next step, in subscription order");
    check(g_publishes == published + 1, "the registry's report went out in that step, once");
    check(status_ready() && worker_sees_them(), "and the world is ready for everyone");
    for (int i = 0; i < 6; ++i) one_step();
    check(g_calls.size() == 3, "nothing is called twice: " + order());
}

void quick_ready_check_starts_as_before() {
    std::printf("joined world: a quick ready check calls them at once\n");
    g_build_us = 30'000;
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    const size_t published = g_publishes;
    until_built();
    all_in_this_step(0, "ab", "in the step of the ready check");
    check(status_ready() && g_publishes == published + 1, "and ready at once, the report out once");
    g_build_us = 1'400'000;
}

void server_world_never_waits() {
    std::printf("server world (dedicated and hosted): everything in the first step\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_SERVER, subs);
    const size_t published = g_publishes;
    until_built();
    all_in_this_step(0, "abc", "in the step that built the registries, before the game reads the save");
    check(status_ready() && g_publishes == published + 1, "ready in that step, the report out once");
}

// The promise does not hang on which world ticked first: had a hosted start ever built from its client world first (the game has not been
// seen to), the server world drops that one's wait and makes a whole load of its own in one step.
void server_world_after_a_client_one() {
    std::printf("a server world while a client world waits: everything in the server world's own first step\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    check(g_calls.empty(), "the client world waits: " + order());
    g_case_kind = KILN_WORLD_SERVER;
    g_last_item_count = 0, g_stable = 0;
    until_built();
    all_in_this_step(0, "abc", "in the step that built the server world's registries, none for the client world");
    check(status_ready(), "ready in that step");
}

void world_stops_between_the_steps() {
    std::printf("joined world: it stops while the callbacks wait\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    KilnWorldEvent ev{sizeof ev, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, 0x5000};
    on_world_event(&ev, nullptr);
    check(!status_ready() && g_world.load() == 0 && !content_held(), "the world is gone, and nothing of its wait is left");
    // no step of the ended world calls anything: the next world's ready check comes first
    g_last_item_count = 0, g_stable = 0;
    one_step();
    check(g_calls.empty(), "nothing runs into the ended world: " + order());
    until_built();
    check(g_calls.empty(), "the next world waits its own step: " + order());
    one_step();
    all_in_this_step(0, "abc", "the next world calls every one once");
}

void subscribers_between_the_steps() {
    std::printf("joined world: a subscriber goes and one comes while the callbacks wait\n");
    std::vector<Sub> subs{{"a", kHeavyUs}, {"b", kHeavyUs}, {"c", kHeavyUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    t_unsubscribe_ready(subs[1].handle);
    Sub late{"d", kHeavyUs};
    t_subscribe_ready(0, &on_ready_cb, &late, &late.handle);
    one_step();
    all_in_this_step(0, "acd", "the ones there now");
    for (int i = 0; i < 6; ++i) one_step();
    check(g_calls.size() == 3, "each once: " + order());
}

// The set of loaded mods changes while the callbacks wait (a mod loaded or reloaded): the load's callbacks first, then the packs again.
void packs_change_between_the_steps() {
    std::printf("joined world: the packs change while the callbacks wait\n");
    std::vector<Sub> subs{{"a", kLightUs}, {"b", kLightUs}};
    reset_case(KILN_WORLD_CLIENT, subs);
    until_built();
    const uint64_t first = generation();
    g_filter_changed.store(true);
    one_step();
    all_in_this_step(0, "ab", "the load's callbacks");
    one_step();
    all_in_this_step(2, "ab", "then those of the packs applied again");
    check(g_calls.size() == 4 && g_calls[0].generation == first && g_calls[0].reason == KILN_CONTENT_WORLD_LOADED &&
              g_calls[2].generation == first + 1 && g_calls[2].reason == KILN_CONTENT_PACKS_RELOADED, "each with its own generation and reason");
}

}  // namespace

int main() {
    setup();
    fake::api.singleton = &singleton;
    fake::map_entries = 1;
    fake::registries_build = &items_registry;
    g_step_now_us = &test_now;
    E.reflection = true;
    E.recipes = false;
    E.items_loading = 0x10, E.items_started = 0x11, E.items_map = 0x20;
    fake::mem[0x7000 + 0x10] = 0, fake::mem[0x7000 + 0x11] = 1;
    fake::write32(kWood, 10);
    joined_world_waits_a_step();
    quick_ready_check_starts_as_before();
    server_world_never_waits();
    server_world_after_a_client_one();
    world_stops_between_the_steps();
    subscribers_between_the_steps();
    packs_change_between_the_steps();
    if (failures) std::printf("join-steps-test: %d check(s) FAILED\n", failures);
    else std::printf("join-steps-test: all checks passed\n");
    return failures ? 1 : 0;
}
