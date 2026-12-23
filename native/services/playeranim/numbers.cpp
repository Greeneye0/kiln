// SPDX-License-Identifier: MIT
// gate: binder playerAnimation (a pose's own numbers, written in kiln.world's stages on actor_animation and locomotion_animation)
#include "numbers.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string_view>

#include "../../core/src/entity_stamp.h"
#include "merge.h"
#include "playback.h"
#include "services/kiln_abilities.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kpa::numbers {
namespace {

constexpr const char* kActor = "keen::ecs::Actor";
constexpr const char* kInput = "keen::ecs::ServerAnimationGraphInput";
constexpr const char* kRow = "anim.pose_numbers";
constexpr int64_t kNoEnd = INT64_MAX;  // the game drops a request whose end is before its clock
constexpr size_t kMaxRequests = 16;    // what the stage's buffer holds; the game has 4
constexpr int32_t kPriority = 900'000; // beside the game's update, inside kiln.creatures' stage (a million), which writes last

const KilnApi* api;
const KilnWorldApi* world;
const KilnCapsApi* caps;
KilnOwner owner;
Layout layout;
std::string layout_why = "the game's type layouts are not read yet";
Ids ids;

template<class T> T load_at(const uint8_t* p) {
    T v;
    std::memcpy(&v, p, sizeof v);
    return v;
}
template<class T> void store_at(uint8_t* p, T v) { std::memcpy(p, &v, sizeof v); }

KilnStr str(std::string_view s) { return {s.data(), s.size()}; }

void say(int32_t level, const std::string& line) {
    if (api && api->log) api->log(owner, level, str(line));
}

// ---- what is held (written on the tick thread, read by the stage) ----

struct Held {
    KilnPaSequence sequence{};
    KilnPaNumber numbers[KILN_PA_POSE_NUMBERS]{};
    uint32_t count = 0;
    // for the fade: it has played (Pre or the stage saw it, whichever came first), and when the start of one that is over goes
    bool seen = false;
    int64_t until = 0;
};
struct Player {  // or a creature
    KilnPaTarget target{};
    std::vector<Held> held;  // the pose that plays, the one asked for after it, and those whose picture still fades
};
std::vector<Player> players;  // by entity: the players first
std::atomic<size_t> held{0}, creatures{0};  // how many of each
std::atomic<uint64_t> dropped{0};
int64_t now = 0;  // the server's clock in this step, for the stage; 0 when no pose has a start time

bool is_player(KilnEntity e) { return e <= kiln::entitystamp::kMaxPlayerId; }

void count_held() {
    const auto first = std::find_if(players.begin(), players.end(), [](const Player& p) { return !is_player(p.target.entity); });
    held = static_cast<size_t>(first - players.begin());
    creatures = static_cast<size_t>(players.end() - first);
}

bool same(const KilnPaSequence& a, const KilnPaSequence& b) { return a.id == b.id && a.time == b.time && a.call == b.call; }

// The same player in the same life; getting on or off something changes only the layout.
bool same_spawn(const KilnPaTarget& a, const KilnPaTarget& b) {
    return a.entity == b.entity && a.generation == b.generation && a.session == b.session && a.player_session == b.player_session;
}

Player* find(KilnEntity e) {
    const auto it = std::lower_bound(players.begin(), players.end(), e, [](const Player& p, KilnEntity x) { return p.target.entity < x; });
    return it != players.end() && it->target.entity == e ? &*it : nullptr;
}

// ---- the stages ----

struct Part {
    uint32_t kind;  // the world the stage runs in (a PREDICTION one takes the CLIENT directory's index)
    const char* program;
    uint32_t contract;
    int32_t stage;
    KilnWrapStageFn fn;
    bool for_creatures = false;  // writes a creature's start too
    KilnHandle wrap = 0;
    std::atomic<bool> on{false};
    bool failed = false;
    int32_t actor_list = -1, actor_slot = -1, input_list = -1, input_slot = -1;
};

struct Run {
    KilnGameSlice* slice;
    const Part* part;
};

uint8_t* slot(const Run& run, const uint64_t* iter, int32_t list, int32_t index, size_t expected) {
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* data = static_cast<uint8_t*>(world->game_slice_slot(run.slice, iter, list, index, &size, &writable));
    return data && (!size || size == expected) ? data : nullptr;
}

bool any_player(const KilnGameSlice* slice) {
    if (!slice || !slice->count) return false;
    if (!slice->entity_ids || slice->entity_stride < 4) return true;
    const auto* base = reinterpret_cast<const uint8_t*>(slice->entity_ids);
    for (uint32_t i = 0; i < slice->count; ++i)
        if (is_player(load_at<uint32_t>(base + static_cast<size_t>(i) * slice->entity_stride))) return true;
    return false;
}

// When the start of something that is over goes.
bool fades(Held& h) {
    if (!h.seen || !now) return false;
    if (!h.until) h.until = now + kFade;
    return now <= h.until;
}

// What a player's requests should hold in this step: the numbers of the pose that plays, then the starts of those that fade, the newest first.
size_t wants(Player* player, const uint8_t* actor, Request* want, size_t most) {
    if (!player) return 0;
    KilnPaSequence active{};
    const bool plays_any = playback::active_sequence(actor, layout.actor_size, &active);
    size_t count = 0;
    for (const bool plays : {true, false})
        for (auto h = player->held.rbegin(); h != player->held.rend(); ++h) {
            if ((plays_any && same(h->sequence, active)) != plays || (!plays && !fades(*h))) continue;
            h->seen = true;
            for (uint32_t i = 0; i < h->count && count < most; ++i) {
                const KilnPaNumber& number = h->numbers[i];
                if (!plays && !std::binary_search(ids.start.begin(), ids.start.end(), number.id)) continue;
                if (std::any_of(want, want + count, [&](const Request& r) { return r.id == number.id; })) continue;
                want[count++] = {number.id, number.value, plays ? kNoEnd : h->until};
            }
        }
    return count;
}

// After actor_animation, server: the requests of a player whose pose plays or fades, and nobody else's. actor_simulation_start begins and ends
// the sequences earlier in the same step, and the game clears all four places at each beginning and each end.
uint32_t KILN_CALL request_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    if (!is_player(e)) return 0;
    const Run& run = *static_cast<Run*>(user);
    uint8_t* actor = slot(run, iter, run.part->actor_list, run.part->actor_slot, layout.actor_size);
    if (!actor) return 0;
    Request want[2 * KILN_PA_POSE_NUMBERS];
    const size_t count = wants(find(e), actor, want, std::size(want));
    uint8_t next[kMaxRequests * 32];
    const size_t bytes = layout.request_count * layout.request_size;
    std::memcpy(next, actor + layout.requests, bytes);
    uint32_t lost = 0;
    if (set_requests(next, layout, ids, want, count, &lost)) {
        world->game_slice_mark(run.slice, iter, run.part->actor_list, run.part->actor_slot);
        std::memcpy(actor + layout.requests, next, bytes);
    }
    if (lost) dropped.fetch_add(lost, std::memory_order_relaxed);
    return 0;
}

// After locomotion_animation, server: a creature's start, while its sequence plays and as long as its picture fades. The game empties the places in
// every step, so nothing has to be taken back. The sequence that plays comes first: the same one again has the new start.
void creature_one(const Run& run, uint64_t* iter, KilnEntity e) {
    Player* creature = find(e);
    const uint8_t* actor = creature ? slot(run, iter, run.part->actor_list, run.part->actor_slot, layout.actor_size) : nullptr;
    uint8_t* input = actor ? slot(run, iter, run.part->input_list, run.part->input_slot, layout.input_size) : nullptr;
    if (!input) return;
    KilnPaSequence active{};
    const bool plays_any = playback::active_sequence(actor, layout.actor_size, &active);
    bool wrote = false;
    for (const bool plays : {true, false})
        for (auto h = creature->held.rbegin(); h != creature->held.rend(); ++h) {
            if ((plays_any && same(h->sequence, active)) != plays || (!plays && !h->seen)) continue;
            h->seen = true;
            for (uint32_t i = 0; i < h->count; ++i) {
                const bool put = put_one(input + layout.places, layout, h->numbers[i], plays);
                wrote |= put;
                if (!put && plays) dropped.fetch_add(1, std::memory_order_relaxed);
            }
        }
    if (wrote) world->game_slice_mark(run.slice, iter, run.part->input_list, run.part->input_slot);
}

// Before and after locomotion_animation, in the server world and the player's own prediction.
uint32_t KILN_CALL around_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    const Run& run = *static_cast<Run*>(user);
    if (!is_player(e)) {
        if (run.part->for_creatures) creature_one(run, iter, e);
        return 0;
    }
    if (run.part->stage == KILN_WRAP_BEFORE) {
        if (uint8_t* input = slot(run, iter, run.part->input_list, run.part->input_slot, layout.input_size)) take_out(input + layout.places, layout, ids);
        return 0;
    }
    const uint8_t* actor = slot(run, iter, run.part->actor_list, run.part->actor_slot, layout.actor_size);
    if (!actor) return 0;
    bool any = false;
    for (size_t i = 0; i < layout.request_count; ++i) any |= ids.has(load_at<uint32_t>(actor + layout.requests + i * layout.request_size + layout.request_id));
    uint8_t* input = any ? slot(run, iter, run.part->input_list, run.part->input_slot, layout.input_size) : nullptr;
    if (!input) return 0;
    uint32_t lost = 0;
    put_in(input + layout.places, actor + layout.requests, layout, ids, &lost);
    // server_to_network_animation_graph_input compares bytes; the component has no tracker of its own
    world->game_slice_mark(run.slice, iter, run.part->input_list, run.part->input_slot);
    if (lost) dropped.fetch_add(lost, std::memory_order_relaxed);
    return 0;
}

template<KilnSliceEntityFn one> void KILN_CALL each_player(KilnGameSlice* slice, void* user) {
    const auto* part = static_cast<const Part*>(user);
    if (!any_player(slice) && !(part->for_creatures && creatures.load(std::memory_order_relaxed) && slice && slice->count)) return;
    Run run{slice, part};
    world->game_slice_iterate(slice, one, &run);
}
constexpr KilnWrapStageFn request_stage = &each_player<&request_one>, around_stage = &each_player<&around_one>;

constexpr uint32_t kActorAnimation = 0xbf5abdf2, kLocomotionAnimation = 0xd318945f;
Part parts[] = {
    {KILN_WORLD_SERVER, "actor_animation", kActorAnimation, KILN_WRAP_AFTER, request_stage},
    {KILN_WORLD_SERVER, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_BEFORE, around_stage},
    {KILN_WORLD_SERVER, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_AFTER, around_stage, true},
    {KILN_WORLD_PREDICTION, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_BEFORE, around_stage},
    {KILN_WORLD_PREDICTION, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_AFTER, around_stage},
};
std::string off_why, prediction_why;  // why the server's stages, the client's, are not there; each written in its world's Pre
std::mutex why_mu;                    // for status, which any thread asks

bool wanted(const Part& part) { return !ids.own.empty() || (part.for_creatures && !ids.creature.empty()); }

bool world_has_stages() {
    return world && world->header.size >= offsetof(KilnWorldApi, game_slice_mark) + sizeof(world->game_slice_mark) && world->game_program_find &&
           world->game_program_contract && world->game_program_list && world->game_program_wrap && world->game_wrap_info && world->game_slice_iterate &&
           world->game_slice_slot && world->game_slice_mark;
}

bool find_component(uint32_t directory, int32_t index, std::string_view component, std::initializer_list<int32_t> lists, int32_t* list, int32_t* at) {
    const std::string_view bare = component.substr(component.rfind(':') + 1);
    for (int32_t l : lists) {
        KilnStr names[64]{};
        const int32_t n = std::min<int32_t>(world->game_program_list(directory, index, l, names, 64), 64);
        for (int32_t i = 0; i < n; ++i) {
            const std::string_view name(names[i].ptr, names[i].len);
            if (name != component && name != bare) continue;
            *list = l;
            *at = i;
            return true;
        }
    }
    return false;
}

void report(uint32_t state, uint32_t reason, const std::string& why) {
    if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) && caps->report)
        caps->report(owner, str(kRow), state, reason, str(why));
}

void fail(Part& part, const std::string& why) {
    part.failed = true;
    part.on = false;
    const std::string text = std::string(part.stage == KILN_WRAP_BEFORE ? "the stage before " : "the stage after ") + part.program + ": " + why;
    std::string& first = part.kind == KILN_WORLD_SERVER ? off_why : prediction_why;
    if (!first.empty()) return;
    {
        std::lock_guard lock(why_mu);
        first = text;
    }
    if (part.kind == KILN_WORLD_SERVER) {
        say(KILN_LOG_WARN, "playeranim: the numbers of mods' poses are off: " + text + ". They play with every number at 0");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, text);
    } else {
        say(KILN_LOG_WARN, "playeranim: this client's prediction makes no room for a pose's numbers: " + text +
                               ". The poses look the same; the game may write \"No space for animation graph float input\" into its log while one plays");
    }
}

// Asks for a part's stage once its world lists its programs, then follows it.
void follow(Part& part) {
    if (part.failed) return;
    const uint32_t directory = part.kind == KILN_WORLD_SERVER ? KILN_WORLD_SERVER : KILN_WORLD_CLIENT;
    if (!part.wrap) {
        if (!world_has_stages()) return fail(part, "kiln.world has no program wraps here");
        const int32_t index = world->game_program_find(directory, str(part.program));
        if (index < 0) return;  // not listed yet
        uint32_t contract = 0, len = 0;
        const KilnResult read = world->game_program_contract(directory, index, &contract, nullptr, 0, &len);
        if ((read != KILN_OK && read != KILN_ERR_BUFFER_TOO_SMALL) || contract != part.contract) return fail(part, "the game changed this program");
        if (!find_component(directory, index, kActor, {KILN_GAME_LIST_WRITE, KILN_GAME_LIST_READ}, &part.actor_list, &part.actor_slot) ||
            !find_component(directory, index, kInput, {KILN_GAME_LIST_WRITE}, &part.input_list, &part.input_slot) ||
            (part.fn == request_stage && part.actor_list != KILN_GAME_LIST_WRITE))
            return fail(part, "it does not take Actor and ServerAnimationGraphInput on this build");
        const KilnResult rc = world->game_program_wrap(owner, part.kind, index, part.stage, kPriority, part.fn, &part, &part.wrap);
        if (rc != KILN_OK || !part.wrap) {
            part.wrap = 0;
            return fail(part, "kiln.world refused it (" + std::to_string(rc) + ")");
        }
    }
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    if (world->game_wrap_info(part.wrap, &info) != KILN_OK) return;
    info.detail[sizeof info.detail - 1] = 0;
    if (info.state == KILN_WRAP_PENDING) return;
    if (info.state != KILN_WRAP_ACTIVE || info.disabled != KILN_WRAP_OK) return fail(part, std::string("kiln.world stopped it (") + info.detail + ")");
    if (std::strncmp(info.detail, "no slot view", 12) == 0) return fail(part, info.detail);
    part.on = true;
}

// The stage is gone: what it had written would stay, with no end. Pre: no slice runs.
void clear_all() {
    for (const Player& p : players) {
        uint32_t size = 0;
        if (!is_player(p.target.entity) || playback::still(&p.target) != KILN_OK) continue;
        auto* actor = static_cast<uint8_t*>(const_cast<void*>(world->component(p.target.entity, fnv1a(kActor), &size)));
        uint32_t lost = 0;
        if (actor && size == layout.actor_size) set_requests(actor + layout.requests, layout, ids, nullptr, 0, &lost);
    }
    players.clear();
    count_held();
}

// Whether what is held for a sequence is needed no more. A start is until the picture has faded, a pose's other numbers only while it plays.
bool over(Held& h, const KilnPaFrame& frame) {
    if (same(h.sequence, frame.active)) {
        h.seen = true;
        return false;
    }
    if (same(h.sequence, frame.pending)) return false;
    const auto starts = [](const KilnPaNumber& n) {
        return std::binary_search(ids.start.begin(), ids.start.end(), n.id) || std::binary_search(ids.creature.begin(), ids.creature.end(), n.id);
    };
    return !fades(h) || std::none_of(h.numbers, h.numbers + h.count, starts);
}

void tell_dropped() {
    static bool told = false;
    if (told || !dropped.load(std::memory_order_relaxed)) return;
    told = true;
    say(KILN_LOG_WARN, "playeranim: a number of a mod's pose found no free place beside the game's in some step and was 0 there (said once)");
}

const Type* array(const TypeDb& db, const Type* t, std::string_view path, size_t* at, size_t* element, size_t* count) {
    const Type* a = member(db, t, path, at);
    a = a ? db.resolve(a) : nullptr;
    if (!a || a->kind != K_STATIC_ARRAY || !a->count) return nullptr;
    const Type* e = db.resolve(a->inner_t);
    if (!e || !e->size || a->size != e->size * a->count) return nullptr;
    *element = e->size;
    *count = a->count;
    return e;
}

}  // namespace

bool Ids::has(uint32_t id) const { return id && std::binary_search(own.begin(), own.end(), id); }

bool read_layout(const TypeDb& db, Layout* out, std::string* why) {
    Layout l;
    const Type *actor = db.get(kActor), *input = db.get(kInput);
    const Type* request = actor ? array(db, actor, "currentServerAction.animationFloatInputRequests", &l.requests, &l.request_size, &l.request_count) : nullptr;
    const Type* place = input ? array(db, input, "animationInputs.floatInputs", &l.places, &l.place_size, &l.place_count) : nullptr;
    if (!request || l.request_count > kMaxRequests || l.request_size > 32 || !offset(db, request, "hash", 4, &l.request_id) ||
        !offset(db, request, "endTime", 8, &l.request_end) || !offset(db, request, "value", 4, &l.request_value)) {
        *why = "the requests of Actor.currentServerAction look different on this build";
        return false;
    }
    if (!place || !offset(db, place, "hash", 4, &l.place_id) || !offset(db, place, "value", 4, &l.place_value) || l.place_count < 2) {
        *why = "the float inputs of ServerAnimationGraphInput look different on this build";
        return false;
    }
    l.actor_size = actor->size;
    l.input_size = input->size;
    *out = l;
    return true;
}

bool set_requests(uint8_t* requests, const Layout& l, const Ids& of, const Request* want, size_t count, uint32_t* lost) {
    bool changed = false;
    const auto at = [&](size_t i) { return requests + i * l.request_size; };
    const auto id_at = [&](size_t i) { return load_at<uint32_t>(at(i) + l.request_id); };
    const auto clear = [&](size_t i) {
        std::memset(at(i), 0, l.request_size);
        changed = true;
    };
    for (size_t i = 0; i < l.request_count; ++i)
        if (of.has(id_at(i)) && std::none_of(want, want + count, [&](const Request& r) { return r.id == id_at(i); })) clear(i);
    for (size_t k = 0; k < count; ++k) {
        const bool fade = want[k].end != kNoEnd;
        size_t to = l.request_count, empty = l.request_count, room = 0;
        for (size_t i = 0; i < l.request_count; ++i) {
            if (id_at(i) == want[k].id) to = i;
            if (id_at(i)) continue;
            ++room;
            empty = std::min(empty, i);
        }
        if (fade && room + (to < l.request_count) < (want[0].end == kNoEnd ? 1u : 3u)) {  // beside a sequence of the game's two stay empty
            if (to < l.request_count) clear(to);
            continue;
        }
        if (to == l.request_count) to = empty;
        for (size_t i = 0; i < l.request_count && to == l.request_count; ++i)
            if (of.has(id_at(i)) && load_at<int64_t>(at(i) + l.request_end) != kNoEnd) to = i;  // a start that only fades makes room
        if (to == l.request_count) {
            ++*lost;
            continue;
        }
        uint8_t* r = at(to);
        if (id_at(to) == want[k].id && load_at<int64_t>(r + l.request_end) == want[k].end && !std::memcmp(r + l.request_value, &want[k].value, 4)) continue;
        clear(to);
        store_at(r + l.request_id, want[k].id);
        store_at(r + l.request_end, want[k].end);
        store_at(r + l.request_value, want[k].value);
    }
    return changed;
}

void take_out(uint8_t* places, const Layout& l, const Ids& of) {
    size_t to = 0;
    for (size_t i = 0; i < l.place_count; ++i) {
        const uint32_t id = load_at<uint32_t>(places + i * l.place_size + l.place_id);
        if (!id) break;
        if (of.has(id)) continue;
        if (to != i) std::memcpy(places + to * l.place_size, places + i * l.place_size, l.place_size);
        ++to;
    }
    for (size_t i = to; i < l.place_count && load_at<uint32_t>(places + i * l.place_size + l.place_id); ++i) std::memset(places + i * l.place_size, 0, l.place_size);
}

void put_in(uint8_t* places, const uint8_t* requests, const Layout& l, const Ids& of, uint32_t* lost) {
    for (size_t k = 0; k < 2 * l.request_count; ++k) {
        const uint8_t* request = requests + k % l.request_count * l.request_size;
        const uint32_t id = load_at<uint32_t>(request + l.request_id);
        const bool fades = k >= l.request_count;  // the numbers of the pose that plays go first
        if (!of.has(id) || (load_at<int64_t>(request + l.request_end) != kNoEnd) != fades) continue;
        size_t to = l.place_count, spare = l.place_count;
        for (size_t i = 0; i < l.place_count; ++i) {
            const uint32_t there = load_at<uint32_t>(places + i * l.place_size + l.place_id);
            if (there == id || !there) {
                if (there || i + 1 < l.place_count) to = i;
                break;
            }
            if (spare == l.place_count && std::find(of.spare.begin(), of.spare.end(), there) != of.spare.end()) spare = i;
        }
        const bool have = to < l.place_count && load_at<uint32_t>(places + to * l.place_size + l.place_id) == id;
        if (!have && spare < l.place_count) to = spare;
        if (to == l.place_count) {
            *lost += !fades;
            continue;
        }
        store_at(places + to * l.place_size + l.place_id, id);
        std::memcpy(places + to * l.place_size + l.place_value, request + l.request_value, 4);
    }
}

bool put_one(uint8_t* places, const Layout& l, const KilnPaNumber& number, bool over) {
    for (size_t i = 0; i < l.place_count; ++i) {
        uint8_t* place = places + i * l.place_size;
        const uint32_t there = load_at<uint32_t>(place + l.place_id);
        if (there && there != number.id) continue;
        if (there && !over) return true;
        store_at(place + l.place_id, number.id);
        store_at(place + l.place_value, number.value);
        return true;
    }
    return false;
}

void bind(const KilnApi* a, KilnOwner o, const KilnWorldApi* w, const KilnCapsApi* c) {
    api = a;
    owner = o;
    world = w;
    caps = c;
}

void load(const TypeDb& db) {
    layout_why.clear();
    read_layout(db, &layout, &layout_why);
}

void use(Ids of) {
    ids = std::move(of);
    if (!layout_why.empty()) {
        if (!ids.own.empty() || !ids.creature.empty())
            say(KILN_LOG_WARN, "playeranim: the numbers of mods' poses are off: " + layout_why + ". They play with every number at 0");
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, layout_why);
    }
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    if (!ids.own.empty() && ids.spare.size() < kSpareFloats.size())
        say(KILN_LOG_INFO, "playeranim: the player's graph reads " + std::to_string(kSpareFloats.size() - ids.spare.size()) +
                               " of the numbers whose places a pose's own take: a pose with two numbers may miss one of them at times");
}

void server_pre() {
    if ((ids.own.empty() && ids.creature.empty()) || !layout_why.empty()) return;
    now = ids.start.empty() && ids.creature.empty() ? 0 : playback::clock();
    for (Part& p : parts)
        if (p.kind == KILN_WORLD_SERVER && wanted(p)) follow(p);
    if (!off_why.empty()) return clear_all();
    std::erase_if(players, [](Player& p) {
        KilnPaFrame frame{};
        KilnResult rc = playback::sequence_frame(&p.target, &frame);
        if (KilnPaTarget now{}; rc == KILN_ECS_ERR_STALE && playback::capture(p.target.entity, &now) == KILN_OK && same_spawn(now, p.target)) {
            p.target = now;
            rc = playback::sequence_frame(&p.target, &frame);
        }
        if (rc == KILN_ECS_ERR_UNREADABLE || rc == KILN_ECS_ERR_BUSY) return false;  // not in this step
        if (rc != KILN_OK) return true;
        std::erase_if(p.held, [&](Held& h) { return over(h, frame); });
        return p.held.empty();  // the stage clears the Actor of whoever is not held
    });
    count_held();
    tell_dropped();
}

void client_pre() {
    if (ids.own.empty() || !layout_why.empty()) return;
    for (Part& p : parts)
        if (p.kind == KILN_WORLD_PREDICTION) follow(p);
}

KilnResult KILN_CALL pose_numbers(const KilnPaTarget* target, const KilnPaSequence* sequence, const KilnPaNumber* numbers, uint32_t count) {
    if (!target || !sequence || !sequence->id || count > KILN_PA_POSE_NUMBERS || (count && !numbers)) return KILN_ERR_INVALID_ARGUMENT;
    if (const auto rc = playback::still(target); rc != KILN_OK) return rc;
    const bool to_player = is_player(target->entity);
    if (!layout_why.empty() || !off_why.empty()) return KILN_ERR_UNAVAILABLE;
    KilnPaNumber given[KILN_PA_POSE_NUMBERS]{};
    for (uint32_t i = 0; i < count; ++i) {
        given[i] = numbers[i];
        if (given[i].id == KILN_PA_NUMBER_START) given[i].id = playback::start_number(sequence->id);
        if (!(to_player ? ids.has(given[i].id) : given[i].id && std::binary_search(ids.creature.begin(), ids.creature.end(), given[i].id)) ||
            !std::isfinite(given[i].value))
            return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t k = 0; k < i; ++k)
            if (given[k].id == given[i].id) return KILN_ERR_INVALID_ARGUMENT;
    }
    KilnPaFrame frame{};
    if (const auto rc = playback::sequence_frame(target, &frame); rc != KILN_OK) return rc;
    if (!same(*sequence, frame.active) && !same(*sequence, frame.pending)) return KILN_ECS_ERR_CONFLICT;
    Player* player = find(target->entity);
    if (!player) {
        if (!count) return KILN_OK;
        const auto at = std::lower_bound(players.begin(), players.end(), target->entity, [](const Player& p, KilnEntity x) { return p.target.entity < x; });
        player = &*players.insert(at, Player{*target, {}});
    } else {
        if (!same_spawn(player->target, *target)) player->held.clear();
        player->target = *target;
    }
    auto mine = std::find_if(player->held.begin(), player->held.end(), [&](const Held& h) { return same(h.sequence, *sequence); });
    if (!count) {
        if (mine != player->held.end()) player->held.erase(mine);
        return KILN_OK;
    }
    if (mine == player->held.end()) {
        mine = player->held.insert(mine, Held{});
        mine->sequence = *sequence;
    }
    std::copy(given, given + count, mine->numbers);
    mine->count = count;
    count_held();
    return KILN_OK;
}

Status status() {
    std::lock_guard lock(why_mu);
    Status s{"unused", {}, ids.own.size() + ids.creature.size(), held.load(), creatures.load(), dropped.load(std::memory_order_relaxed)};
    if (!layout_why.empty() || !off_why.empty()) s.state = "off", s.reason = layout_why.empty() ? off_why : layout_why;
    else if (!ids.own.empty() || !ids.creature.empty()) {
        const bool on = std::all_of(std::begin(parts), std::end(parts), [](const Part& p) { return p.kind != KILN_WORLD_SERVER || p.on || !wanted(p); });
        const bool predicted =
            !ids.own.empty() && std::all_of(std::begin(parts), std::end(parts), [](const Part& p) { return p.kind != KILN_WORLD_PREDICTION || p.on; });
        s.state = on || predicted ? "on" : "waiting";
        s.reason = prediction_why;
    }
    return s;
}

}  // namespace kpa::numbers
