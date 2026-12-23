// SPDX-License-Identifier: MIT
// gate: binder creatureState (one screen's own graph numbers: written in kiln.world's Before stage on client_update_animation_graph_2, a client's animation only)
// kiln.creatures: this screen's own creature graphs (graph_input_show / _hide / graph_screen_get, since 0.2.0-dev.33.28).
//
// A game client plays every creature's graph itself, by ClientAnimationGraphInput: the server's numbers and state, filled
// into its client world. One Before stage on client_update_animation_graph_2 reads it for graph_screen_get and writes the
// numbers mods show into its animationInputs.floatInputs, so the graph of this screen reads them and nobody else does.
// The component has ServerAnimationGraphInput's base (BaseAnimationGraphInput): the same places and the same state.
//
// The program runs for everything drawn with a graph, thousands of entities in a base. So only creatures a mod shows a
// number on or asks about are followed: a slice without one costs a look through its entity ids, and the game's iterator
// goes no further than the last one in it.
//
// As read in client 27410447, the game fills the component anew in every client step before this program
// (network_to_client_animation_graph_input copies the whole block, client_clear_animation_graph_inputs empties it for what
// has no network input). Nothing here relies on it: a mark in the first empty place tells whether it did, and if not, the
// stage first puts back what it wrote over (screen_write). The component is in the program's write list. It is not marked
// as written: what this screen shows is nobody's news.
//
// Threads: the *_api functions run on any thread, the stage on the slice's, the Pre and the world event on the client
// world's. All that they share is under g_screen_mu, which is not held over calls into the game but for the stage's wrap.
#include <algorithm>
#include <bit>
#include <chrono>
#include <climits>
#include <cmath>
#include <cstddef>
#include <cstring>

#include "internal.h"
#include "../owner_retire.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

constexpr char kScreenProgram[] = "client_update_animation_graph_2";
constexpr char kScreenComponent[] = "ClientAnimationGraphInput";
constexpr char kScreenType[] = "keen::ecs::ClientAnimationGraphInput";
// Befores run high priority first: the last one has the say, so a number shown here wins over a mod's own write.
constexpr int32_t kScreenPriority = INT32_MIN;
// A creature nobody asks about any more, or (where kiln.world cannot tell whether it is still there) one the program no
// longer meets, is forgotten after this many client steps.
constexpr uint64_t kScreenUnmet = 256;
// What the stage leaves in the value of the first empty place, whose id stays 0: no graph reads it, and it is gone once
// the game has filled the component anew.
constexpr uint32_t kScreenMark = 0x4e4c494bu;  // "KILN"

const KilnWorldApi* SW = nullptr;

struct Shown {
    KilnOwner owner;
    uint32_t input;
    uint32_t bits;
};

// What the stage found in a place before it wrote its own there.
struct Placed {
    uint32_t input;
    bool was_there;
    uint32_t before;
    uint32_t wrote;
};

struct Number {
    uint32_t input;
    uint32_t bits;
    bool shown;  // the stage wrote it, for a mod
};

struct Screen {
    uint32_t generation = 0;      // kiln.world's, 0 until it could be read
    std::vector<Shown> shown;     // in the order each owner began to show: the last wins
    std::vector<Placed> placed;   // what the stage wrote in its last step here, in that order
    std::vector<Number> numbers;  // the places as the stage left them
    bool timed = false;           // `since_ns` is when its state began
    uint32_t state = 0, retrigger = 0;
    uint64_t followed = 0;        // the client step it was first shown or asked about in
    uint64_t asked = 0;           // the last one it was asked about in, 0: never
    uint64_t met = 0;             // the last one the program ran it in, 0: never
    int64_t since_ns = 0;
};

std::mutex g_screen_mu;
std::unordered_map<KilnEntity, Screen> g_screen;
uint64_t g_screen_step = 1;      // client world steps
uint64_t g_screen_from = 0;      // the step the stage first ran in in this world, 0: not yet
KilnHandle g_screen_wrap = 0;
int32_t g_screen_list = -1, g_screen_slot = -1;
bool g_screen_tried = false;
int64_t g_screen_off_state = -1, g_screen_off_retrigger = -1, g_screen_off_numbers = -1;
uint32_t g_screen_places = 0, g_screen_place_size = 0, g_screen_off_hash = 0, g_screen_off_value = 0;
uint64_t g_screen_need = 0;      // bytes of the component the stage touches
const char* g_screen_why = nullptr;  // set: this build or game has no such write, and why (process-lifetime text)
bool g_screen_missed = false;    // the program ran a followed creature whose component the stage could not reach
bool g_screen_reached = false;   // it reached one's

int64_t screen_steady_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
int64_t (*g_screen_now)() = &screen_steady_ns;

bool screen_is_client() {
    return g_api && g_api->size >= offsetof(KilnApi, side) + sizeof(g_api->side) && g_api->side && g_api->side() == KILN_SIDE_CLIENT;
}

bool screen_layout() {
    if (g_screen_tried) return g_screen_off_numbers >= 0;
    g_screen_tried = true;
    TypeInfo t, element;
    std::string err;
    uint32_t state = 0, state_size = 0, retrigger = 0, retrigger_size = 0, off = 0, size = 0, hash = 0, hash_size = 0, value = 0,
             value_size = 0;
    if (!type_info(kScreenType, &t, &err) || !type_info("keen::AnimationGraphFloatInput", &element, &err) ||
        !field_layout(t, "animationStateId", &state, &state_size) || state_size != 4 ||
        !field_layout(t, "retriggerCount", &retrigger, &retrigger_size) || retrigger_size != 4 ||
        !field_layout(t, "animationInputs.floatInputs", &off, &size) || !field_layout(element, "hash", &hash, &hash_size) ||
        !field_layout(element, "value", &value, &value_size) || hash_size != 4 || value_size != 4 || element.size < 8 || !size ||
        size % element.size || off + static_cast<uint64_t>(size) > t.size) {
        g_screen_why = "the client's graph input has no such layout on this game build";
        KC_W("graph numbers and states of this screen: %s (%s)", g_screen_why, err.c_str());
        return false;
    }
    g_screen_off_state = state;
    g_screen_off_retrigger = retrigger;
    g_screen_places = size / element.size;
    g_screen_place_size = element.size;
    g_screen_off_hash = hash;
    g_screen_off_value = value;
    g_screen_off_numbers = off;
    g_screen_need = std::max<uint64_t>({uint64_t{state} + 4, uint64_t{retrigger} + 4, uint64_t{off} + size});
    return true;
}

uint8_t* place_at(uint8_t* d, uint32_t i) { return d + g_screen_off_numbers + static_cast<size_t>(i) * g_screen_place_size; }

uint32_t hash_at(uint8_t* d, uint32_t i) {
    uint32_t h = 0;
    std::memcpy(&h, place_at(d, i) + g_screen_off_hash, 4);
    return h;
}

uint32_t value_at(const uint8_t* place) {
    uint32_t bits = 0;
    std::memcpy(&bits, place + g_screen_off_value, 4);
    return bits;
}

// The place that holds `input`, else the first empty one with *empty set, else null. The list ends at the first empty one.
uint8_t* find_place(uint8_t* d, uint32_t input, bool* empty) {
    *empty = false;
    for (uint32_t i = 0; i < g_screen_places; ++i) {
        const uint32_t h = hash_at(d, i);
        if (h == input) return place_at(d, i);
        if (!h) {
            *empty = true;
            return place_at(d, i);
        }
    }
    return nullptr;
}

const Shown* shown_of(const Screen& s, uint32_t input) {
    for (auto it = s.shown.rbegin(); it != s.shown.rend(); ++it)
        if (it->input == input) return &*it;
    return nullptr;
}

// The game has not filled the component since the stage last wrote there.
bool still_ours(const Screen& s, uint8_t* d) {
    if (s.placed.empty()) return false;
    for (uint32_t i = 0; i < g_screen_places; ++i)
        if (!hash_at(d, i)) return value_at(place_at(d, i)) == kScreenMark;
    for (const Placed& p : s.placed) {  // no empty place for the mark
        bool empty = false;
        const uint8_t* place = find_place(d, p.input, &empty);
        if (!place || value_at(place) != p.wrote) return false;
    }
    return true;
}

void put_back(const Screen& s, uint8_t* d) {
    for (uint32_t i = 0; i < g_screen_places; ++i)
        if (!hash_at(d, i)) {
            std::memset(place_at(d, i), 0, g_screen_place_size);
            break;
        }
    for (auto p = s.placed.rbegin(); p != s.placed.rend(); ++p) {
        bool empty = false;
        uint8_t* place = find_place(d, p->input, &empty);
        if (!place || empty || value_at(place) != p->wrote) continue;  // somebody else's by now
        const uint32_t index = static_cast<uint32_t>((place - place_at(d, 0)) / g_screen_place_size);
        if (!p->was_there && (index + 1 == g_screen_places || !hash_at(d, index + 1)))
            std::memset(place, 0, g_screen_place_size);
        else  // with a number behind it, an empty place would hide that one: 0 is what no number reads as
            std::memcpy(place + g_screen_off_value, &p->before, 4);
    }
}

void screen_write(Screen& s, uint8_t* d) {
    if (still_ours(s, d)) put_back(s, d);
    s.placed.clear();
    for (const Shown& show : s.shown) {
        if (shown_of(s, show.input) != &show) continue;
        bool empty = false;
        uint8_t* place = find_place(d, show.input, &empty);
        if (!place) continue;  // every place is taken
        s.placed.push_back(Placed{show.input, !empty, empty ? 0 : value_at(place), show.bits});
        if (empty) std::memcpy(place + g_screen_off_hash, &show.input, 4);
        std::memcpy(place + g_screen_off_value, &show.bits, 4);
    }
    if (s.placed.empty()) return;
    for (uint32_t i = 0; i < g_screen_places; ++i)
        if (!hash_at(d, i)) {
            std::memcpy(place_at(d, i) + g_screen_off_value, &kScreenMark, 4);
            break;
        }
}

void screen_read(Screen& s, uint8_t* d) {
    uint32_t state = 0, retrigger = 0;
    std::memcpy(&state, d + g_screen_off_state, 4);
    std::memcpy(&retrigger, d + g_screen_off_retrigger, 4);
    if (!s.met) {
        // one that comes into view starts its clip now; one that was there when it was first asked about did earlier
        s.timed = g_screen_step > std::max(s.followed, g_screen_from) + 1;
        s.since_ns = g_screen_now();
    } else if (state != s.state || retrigger != s.retrigger) {
        s.timed = true;
        s.since_ns = g_screen_now();
    }
    s.state = state;
    s.retrigger = retrigger;
    s.met = g_screen_step;
    s.numbers.clear();
    for (uint32_t i = 0; i < g_screen_places; ++i) {
        const uint32_t h = hash_at(d, i);
        if (!h) break;
        const bool shown = std::any_of(s.placed.begin(), s.placed.end(), [h](const Placed& p) { return p.input == h; });
        s.numbers.push_back(Number{h, value_at(place_at(d, i)), shown});
    }
}

// The followed creatures of one slice, in its order.
struct Run {
    KilnGameSlice* slice;
    int32_t list, slot;
    std::vector<KilnEntity> followed;
    size_t next = 0;
};

uint32_t KILN_CALL screen_each(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    Run& run = *static_cast<Run*>(user);
    if (e != run.followed[run.next]) return 0;
    const uint32_t last = ++run.next == run.followed.size();
    uint32_t n = 0;
    uint8_t writable = 0;
    auto* d = static_cast<uint8_t*>(SW->game_slice_slot(run.slice, iter, run.list, run.slot, &n, &writable));
    std::lock_guard lock(g_screen_mu);
    if (!d || (n && n < g_screen_need)) {
        g_screen_missed = true;
        return last;
    }
    g_screen_reached = true;
    const auto it = g_screen.find(e);
    if (it == g_screen.end()) return last;
    screen_write(it->second, d);
    screen_read(it->second, d);
    return last;
}

void KILN_CALL screen_stage(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || !slice->entity_ids) return;
    Run run{slice, -1, -1, {}};
    {
        std::lock_guard lock(g_screen_mu);
        if (g_screen_off_numbers < 0) return;
        if (!g_screen_from) g_screen_from = g_screen_step;
        if (g_screen.empty()) return;
        run.list = g_screen_list;
        run.slot = g_screen_slot;
        const auto* id = reinterpret_cast<const uint8_t*>(slice->entity_ids);
        for (uint32_t i = 0; i < slice->count; ++i, id += slice->entity_stride) {
            KilnEntity e = 0;
            std::memcpy(&e, id, sizeof e);
            if (g_screen.contains(e)) run.followed.push_back(e);
        }
    }
    if (!run.followed.empty()) SW->game_slice_iterate(slice, &screen_each, &run);
}

bool screen_find_slot(int32_t index) {
    for (int32_t list : {int32_t(KILN_GAME_LIST_READ), int32_t(KILN_GAME_LIST_READ_OPT), int32_t(KILN_GAME_LIST_WRITE),
                         int32_t(KILN_GAME_LIST_WRITE_OPT)}) {
        KilnStr names[64]{};
        const int32_t n = SW->game_program_list(KILN_WORLD_CLIENT, index, list, names, 64);
        for (int32_t i = 0; i < n && i < 64; ++i)
            if (sv(names[i]) == kScreenComponent || sv(names[i]) == kScreenType) {
                g_screen_list = list;
                g_screen_slot = i;
                return true;
            }
    }
    return false;
}

// The stage, once a client world lists the program. Call with g_screen_mu held, on the client world's thread.
void screen_ask() {
    if (g_screen_why) return;
    if (g_screen_wrap) {
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        if (SW->game_wrap_info(g_screen_wrap, &info) != KILN_OK) {
            g_screen_wrap = 0;
            return;
        }
        info.detail[sizeof info.detail - 1] = 0;
        if (info.state == KILN_WRAP_PENDING || (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK)) {
            if (info.state == KILN_WRAP_ACTIVE && g_screen_missed && !g_screen_reached) {
                g_screen_why = "the client's graph input cannot be reached on this game build";
                KC_W("graph numbers and states of this screen: %s (%s)", g_screen_why, info.detail);
            }
            return;
        }
        KC_W("graph numbers and states of this screen: kiln.world stopped the stage on %s (%s)", kScreenProgram, info.detail);
        g_screen_why = "the stage on the client's graph program was stopped (kiln.log)";
        return;
    }
    if (!screen_layout()) return;
    const int32_t index = SW->game_program_find(KILN_WORLD_CLIENT, kstr(kScreenProgram));
    if (index < 0) return;  // no client world's programs yet
    if (!screen_find_slot(index)) {
        g_screen_why = "the client's graph program has no such input on this game build";
        KC_W("graph numbers and states of this screen: %s", g_screen_why);
        return;
    }
    const KilnResult rc = SW->game_program_wrap(g_owner, KILN_WORLD_CLIENT, index, KILN_WRAP_BEFORE, kScreenPriority, &screen_stage,
                                                nullptr, &g_screen_wrap);
    if (rc != KILN_OK || !g_screen_wrap) {
        g_screen_wrap = 0;
        g_screen_why = "kiln.world refused the stage on the client's graph program";
        KC_W("graph numbers and states of this screen: %s (%d)", g_screen_why, static_cast<int>(rc));
    }
}

// Whether this screen still has the creature, by kiln.world: KILN_ERR_NOT_FOUND no, KILN_OK with its generation, anything
// else: it cannot tell. Without g_screen_mu.
KilnResult screen_open(KilnEntity e, uint32_t* generation) {
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    const KilnResult rc = SW->entity_open(g_owner, 0, KILN_WORLD_CLIENT, 0, e, &ref);
    *generation = rc == KILN_OK ? ref.generation : 0;
    return rc;
}

// Forget it: call with g_screen_mu held, `rc` and `generation` from screen_open.
bool screen_over(Screen& s, KilnResult rc, uint32_t generation) {
    if (rc == KILN_OK && generation) {
        if (!s.generation) s.generation = generation;
        if (s.generation != generation) return true;  // the id names another creature now
    } else if (rc == KILN_ERR_NOT_FOUND) {
        if (!s.shown.empty() || s.met) return true;
    } else if (g_screen_step > std::max({s.met, s.followed, g_screen_from}) + kScreenUnmet) {
        return true;
    }
    // what a mod no longer shows is out of the component with the next time the program runs it
    const bool written = !s.placed.empty() && g_screen_step <= s.met + kScreenUnmet;
    return s.shown.empty() && !written && g_screen_step > s.asked + kScreenUnmet;
}

void KILN_CALL screen_pre(const KilnTickInfo*, void*) {
    struct Check {
        KilnEntity entity;
        KilnResult rc;
        uint32_t generation;
    };
    std::vector<Check> checks;
    {
        std::lock_guard lock(g_screen_mu);
        ++g_screen_step;
        if (g_screen.empty()) return;
        screen_ask();
        checks.reserve(g_screen.size());
        for (const auto& [e, s] : g_screen) {
            // One only read, that the program ran in the last step, is still the same.
            const bool sure = s.shown.empty() && s.generation && s.met + 1 == g_screen_step;
            checks.push_back(Check{e, sure ? KILN_OK : KILN_ERR_UNAVAILABLE, sure ? s.generation : 0});
        }
    }
    for (Check& c : checks)
        if (c.rc != KILN_OK) c.rc = screen_open(c.entity, &c.generation);
    std::lock_guard lock(g_screen_mu);
    for (const Check& c : checks) {
        const auto it = g_screen.find(c.entity);
        if (it != g_screen.end() && screen_over(it->second, c.rc, c.generation)) g_screen.erase(it);
    }
}

void KILN_CALL screen_world_event(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_CLIENT || ev->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lock(g_screen_mu);
    g_screen.clear();
    g_screen_from = 0;
}

void screen_answer(const Screen& s, uint32_t input, KilnCreatureScreenGraph* out) {
    out->state_id = s.state;
    out->seconds = s.timed ? static_cast<float>(static_cast<double>(g_screen_now() - s.since_ns) / 1e9) : -1;
    if (!input) return;
    for (const Number& x : s.numbers)
        if (x.input == input) {
            out->value = std::bit_cast<float>(x.bits);
            out->source = x.shown ? KILN_SCREEN_NUMBER_SHOWN : KILN_SCREEN_NUMBER_GAME;
            return;
        }
}

// Why the calls can do nothing here, or null. Call with g_screen_mu held.
const char* screen_refusal() {
    if (!screen_is_client()) return "only a game client draws creatures";
    if (!SW) return "kiln.world has no program wraps here";
    return g_screen_why;
}

}  // namespace

void anim_screen_init(const KilnApi* api) {
    const auto* w = static_cast<const KilnWorldApi*>(api->service(kstr(KILN_WORLD_SERVICE), 1));
    if (!w || w->header.size < offsetof(KilnWorldApi, game_slice_slot) + sizeof(void*) || !w->entity_open || !w->game_program_find ||
        !w->game_program_list || !w->game_program_wrap || !w->game_wrap_info || !w->game_slice_iterate || !w->game_slice_slot)
        return;
    if (!screen_is_client() || api->size < offsetof(KilnApi, subscribe_world_tick) + sizeof(api->subscribe_world_tick) ||
        !api->subscribe_world_tick)
        return;
    KilnHandle h = 0;
    if (api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &screen_pre, nullptr, &h) != KILN_OK) return;
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(g_owner, &screen_world_event, nullptr, &h);
    SW = w;
}

void anim_screen_release_owner(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard lock(g_screen_mu);
    for (auto& [e, s] : g_screen) std::erase_if(s.shown, [owner](const Shown& x) { return x.owner == owner; });
}

KilnResult KILN_CALL graph_input_show_api(KilnOwner owner, KilnEntity e, uint32_t input, float value, KilnStr* out_reason) {
    auto no = [&](KilnResult rc, const char* why) {
        if (out_reason) *out_reason = kstr(why);  // literals: they outlive the call
        return rc;
    };
    if (out_reason) *out_reason = KilnStr{"", 0};
    if (!owner || !e || !input) return no(KILN_ERR_INVALID_ARGUMENT, "owner, creature and number id must not be 0");
    if (!std::isfinite(value)) return no(KILN_ERR_INVALID_ARGUMENT, "the value must be a finite number");
    if (kiln::retire::gone(owner)) return no(KILN_ERR_REVOKED, "the mod has unloaded");
    bool known = false;
    {
        std::lock_guard lock(g_screen_mu);
        if (const char* why = screen_refusal()) return no(KILN_ERR_UNAVAILABLE, why);
        const auto it = g_screen.find(e);
        known = it != g_screen.end() && it->second.generation;
    }
    uint32_t generation = 0;
    if (!known && screen_open(e, &generation) == KILN_ERR_NOT_FOUND) return no(KILN_ERR_NOT_FOUND, "this screen has no such creature");
    std::lock_guard lock(g_screen_mu);
    if (kiln::retire::gone(owner)) return no(KILN_ERR_REVOKED, "the mod has unloaded");
    Screen& s = g_screen[e];
    if (!s.followed) s.followed = g_screen_step;
    if (!s.generation) s.generation = generation;
    const uint32_t bits = std::bit_cast<uint32_t>(value);
    for (Shown& x : s.shown)
        if (x.owner == owner && x.input == input) {
            x.bits = bits;
            return KILN_OK;
        }
    s.shown.push_back(Shown{owner, input, bits});
    return KILN_OK;
}

KilnResult KILN_CALL graph_input_hide_api(KilnOwner owner, KilnEntity e, uint32_t input) {
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_screen_mu);
    const auto it = g_screen.find(e);
    if (it == g_screen.end()) return KILN_ERR_NOT_FOUND;
    const size_t n = std::erase_if(it->second.shown, [&](const Shown& x) { return x.owner == owner && (!input || x.input == input); });
    return n ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL graph_screen_get_api(KilnEntity e, uint32_t input, KilnCreatureScreenGraph* out) {
    if (!out || out->size < sizeof(KilnCreatureScreenGraph) || !e) return KILN_ERR_INVALID_ARGUMENT;
    out->state_id = 0;
    out->seconds = -1;
    out->value = 0;
    out->source = KILN_SCREEN_NUMBER_NONE;
    out->waiting = 0;
    {
        std::lock_guard lock(g_screen_mu);
        if (screen_refusal()) return KILN_ERR_UNAVAILABLE;
        Screen& s = g_screen[e];
        if (!s.followed) s.followed = g_screen_step;
        s.asked = g_screen_step;
        if (s.met) {
            screen_answer(s, input, out);
            return KILN_OK;
        }
    }
    uint32_t generation = 0;
    if (screen_open(e, &generation) == KILN_ERR_NOT_FOUND) return KILN_ERR_NOT_FOUND;
    out->waiting = 1;
    return KILN_OK;
}

}  // namespace kcr
