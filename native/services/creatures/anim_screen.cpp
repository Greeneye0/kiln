// SPDX-License-Identifier: MIT
// kiln.creatures: this screen's own creature graphs (graph_input_show / _hide / graph_screen_get, since 0.2.0-dev.33.28).
//
// A game client plays every creature's graph itself, by ClientAnimationGraphInput: the server's numbers and state, filled
// into its client world. One Before stage on client_update_animation_graph_2 reads it for graph_screen_get and writes the
// numbers mods show into its animationInputs.floatInputs, so the graph of this screen reads them and nobody else does.
// The component has ServerAnimationGraphInput's base (BaseAnimationGraphInput): the same places and the same state.
//
// Whether the game fills the component anew each step or only on a change is not relied on: the stage keeps what stood
// in a place before it wrote there, takes a value it did not write for the server's new one, and puts that back when the
// number is no longer shown.
//
// Threads: the *_api functions run on any thread, the stage on the slice's, the Pre and the world event on the client
// world's. All that they share is under g_screen_mu.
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
// A creature only read, that the program no longer meets, is forgotten after this many client steps.
constexpr uint64_t kScreenUnmet = 256;

const KilnWorldApi* SW = nullptr;

struct Shown {
    KilnOwner owner;
    uint32_t input;
    uint32_t bits;
};

// What the stage found in a place before it wrote its own there.
struct Replaced {
    uint32_t input;
    bool was_there;
    uint32_t before;
    uint32_t wrote;
};

struct Screen {
    uint32_t generation = 0;         // kiln.world's, 0 until the client's Pre read it
    std::vector<Shown> shown;        // in the order each owner began to show: the last wins
    std::vector<Replaced> replaced;
    std::vector<std::pair<uint32_t, uint32_t>> numbers;  // {id, value bits} as the stage left them
    bool met = false;                // the stage has seen its graph
    bool timed = false;              // `since` is when its state began
    uint32_t state = 0, retrigger = 0;
    uint64_t met_step = 0;
    int64_t since_ns = 0;
};

std::mutex g_screen_mu;
std::unordered_map<KilnEntity, Screen> g_screen;
bool g_screen_watch = false;     // a mod reads: every creature the program meets is followed
uint64_t g_screen_step = 1;      // client world steps
uint64_t g_screen_from = 0;      // the step the stage first followed all of them in this world, 0: not yet
KilnHandle g_screen_wrap = 0;
int32_t g_screen_list = -1, g_screen_slot = -1;
bool g_screen_tried = false;
int64_t g_screen_off_state = -1, g_screen_off_retrigger = -1, g_screen_off_numbers = -1;
uint32_t g_screen_places = 0, g_screen_place_size = 0, g_screen_off_hash = 0, g_screen_off_value = 0;
uint64_t g_screen_need = 0;      // bytes of the component the stage touches
const char* g_screen_why = nullptr;  // set: this build or game has no such write, and why (process-lifetime text)
uint64_t g_screen_misses = 0;    // entities the program ran whose component the stage could not reach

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

void screen_write(Screen& s, uint8_t* d) {
    // no longer shown: what the server had is back, or the place it did not have is empty again
    for (size_t i = s.replaced.size(); i-- > 0;) {
        const Replaced& r = s.replaced[i];
        if (shown_of(s, r.input)) continue;
        bool empty = false;
        uint8_t* place = find_place(d, r.input, &empty);
        uint32_t cur = 0;
        if (place && !empty) std::memcpy(&cur, place + g_screen_off_value, 4);
        if (place && !empty && cur == r.wrote) {
            const uint32_t index = static_cast<uint32_t>((place - place_at(d, 0)) / g_screen_place_size);
            if (r.was_there) {
                std::memcpy(place + g_screen_off_value, &r.before, 4);
            } else if (index + 1 == g_screen_places || !hash_at(d, index + 1)) {
                std::memset(place, 0, g_screen_place_size);
            } else {  // somebody's number follows: an empty place would hide it, and 0 is what no number reads as
                const uint32_t zero = 0;
                std::memcpy(place + g_screen_off_value, &zero, 4);
            }
        }
        s.replaced.erase(s.replaced.begin() + static_cast<ptrdiff_t>(i));
    }
    for (const Shown& show : s.shown) {
        if (shown_of(s, show.input) != &show) continue;
        bool empty = false;
        uint8_t* place = find_place(d, show.input, &empty);
        if (!place) continue;  // every place is taken
        auto r = std::find_if(s.replaced.begin(), s.replaced.end(), [&](const Replaced& x) { return x.input == show.input; });
        uint32_t cur = 0;
        if (!empty) std::memcpy(&cur, place + g_screen_off_value, 4);
        if (r == s.replaced.end()) {
            s.replaced.push_back(Replaced{show.input, !empty, cur, show.bits});
        } else {
            if (empty || cur != r->wrote) {  // the game filled the component anew
                r->was_there = !empty;
                r->before = cur;
            }
            r->wrote = show.bits;
        }
        if (empty) std::memcpy(place + g_screen_off_hash, &show.input, 4);
        std::memcpy(place + g_screen_off_value, &show.bits, 4);
    }
}

void screen_read(Screen& s, uint8_t* d) {
    uint32_t state = 0, retrigger = 0;
    std::memcpy(&state, d + g_screen_off_state, 4);
    std::memcpy(&retrigger, d + g_screen_off_retrigger, 4);
    if (!s.met) {
        // a creature that comes into view starts its clip now; one that was there when the following began did earlier
        s.met = true;
        s.timed = g_screen_from && g_screen_step > g_screen_from + 1;
        s.since_ns = g_screen_now();
    } else if (state != s.state || retrigger != s.retrigger) {
        s.timed = true;
        s.since_ns = g_screen_now();
    }
    s.state = state;
    s.retrigger = retrigger;
    s.met_step = g_screen_step;
    s.numbers.clear();
    for (uint32_t i = 0; i < g_screen_places; ++i) {
        const uint32_t h = hash_at(d, i);
        if (!h) break;
        uint32_t bits = 0;
        std::memcpy(&bits, place_at(d, i) + g_screen_off_value, 4);
        s.numbers.emplace_back(h, bits);
    }
}

uint32_t KILN_CALL screen_each(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto it = g_screen.find(e);
    if (it == g_screen.end()) {
        if (!g_screen_watch) return 0;
        it = g_screen.try_emplace(e).first;
    }
    uint32_t n = 0;
    uint8_t writable = 0;
    auto* d = static_cast<uint8_t*>(SW->game_slice_slot(static_cast<KilnGameSlice*>(user), iter, g_screen_list, g_screen_slot, &n, &writable));
    if (!d || (n && n < g_screen_need)) {
        ++g_screen_misses;
        return 0;
    }
    // The program only reads the component: the write is this screen's own, so no mark and no write list is needed.
    screen_write(it->second, d);
    screen_read(it->second, d);
    return 0;
}

void KILN_CALL screen_stage(KilnGameSlice* slice, void*) {
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count) return;
    std::lock_guard lock(g_screen_mu);
    if (g_screen_off_numbers < 0 || (g_screen.empty() && !g_screen_watch)) return;
    if (g_screen_watch && !g_screen_from) g_screen_from = g_screen_step;
    SW->game_slice_iterate(slice, &screen_each, slice);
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
        if (info.state == KILN_WRAP_PENDING || (info.state == KILN_WRAP_ACTIVE && info.disabled == KILN_WRAP_OK)) {
            if (info.state == KILN_WRAP_ACTIVE && g_screen_misses) g_screen_why = "the client's graph input cannot be reached on this game build";
            return;
        }
        info.detail[sizeof info.detail - 1] = 0;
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

void KILN_CALL screen_pre(const KilnTickInfo*, void*) {
    std::lock_guard lock(g_screen_mu);
    ++g_screen_step;
    if (g_screen.empty() && !g_screen_watch) return;
    screen_ask();
    for (auto it = g_screen.begin(); it != g_screen.end();) {
        Screen& s = it->second;
        bool gone = false;
        if (!s.shown.empty()) {
            // what is shown ends with its creature, also when the id names another one now
            KilnObjectRef ref{};
            ref.size = sizeof ref;
            const KilnResult rc = SW->entity_open(g_owner, 0, KILN_WORLD_CLIENT, 0, it->first, &ref);
            if (rc == KILN_ERR_NOT_FOUND) gone = true;
            else if (rc == KILN_OK && ref.generation) {
                if (!s.generation) s.generation = ref.generation;
                gone = s.generation != ref.generation;
            }
        } else if (g_screen_step > std::max(s.met_step, g_screen_from) + kScreenUnmet) {
            gone = true;  // only read, or no longer shown, and the program has not met it for a long while
        }
        it = gone ? g_screen.erase(it) : std::next(it);
    }
}

void KILN_CALL screen_world_event(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_CLIENT || ev->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lock(g_screen_mu);
    g_screen.clear();
    g_screen_from = 0;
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
    std::lock_guard lock(g_screen_mu);
    if (const char* why = screen_refusal()) return no(KILN_ERR_UNAVAILABLE, why);
    Screen& s = g_screen[e];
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
    out->reserved = 0;
    std::lock_guard lock(g_screen_mu);
    if (screen_refusal()) return KILN_ERR_UNAVAILABLE;
    g_screen_watch = true;
    const auto it = g_screen.find(e);
    if (it == g_screen.end() || !it->second.met) return KILN_ERR_NOT_FOUND;
    const Screen& s = it->second;
    out->state_id = s.state;
    out->seconds = s.timed ? static_cast<float>(static_cast<double>(g_screen_now() - s.since_ns) / 1e9) : -1;
    if (!input) return KILN_OK;
    if (const Shown* show = shown_of(s, input)) {
        out->value = std::bit_cast<float>(show->bits);
        out->source = KILN_SCREEN_NUMBER_SHOWN;
        return KILN_OK;
    }
    for (const auto& [id, bits] : s.numbers)
        if (id == input) {
            out->value = std::bit_cast<float>(bits);
            out->source = KILN_SCREEN_NUMBER_GAME;
            break;
        }
    return KILN_OK;
}

}  // namespace kcr
