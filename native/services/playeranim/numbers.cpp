// SPDX-License-Identifier: MIT
// gate: binder playerAnimation (a pose's own numbers, written in kiln.world's stages on the programs that fill and carry a graph's inputs)
#include "numbers.h"

#include <algorithm>
#include <atomic>
#include <bit>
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
constexpr const char* kNetwork = "keen::ecs::NetworkAnimationGraphInput";
constexpr const char* kClient = "keen::ecs::ClientAnimationGraphInput";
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

struct Number {
    uint32_t id = 0;
    float value = 0;    // a number of the mod's own
    int64_t start = 0;  // or a start, in nanoseconds of the server's clock
};
struct Held {
    KilnPaSequence sequence{};
    Number numbers[KILN_PA_POSE_NUMBERS]{};
    uint32_t count = 0;
    // for the fade: it has played (Pre or the stage saw it, whichever came first), and when the start of one that is over goes
    bool seen = false;
    int64_t until = 0;
};
struct Player {  // or a creature
    KilnPaTarget target{};
    std::vector<Held> held;  // the pose that plays, the one asked for after it, and those whose picture still fades
    Sent sent;               // what its places hold in this step
};
std::vector<Player> players;  // by entity: the players first
std::atomic<size_t> held{0}, creatures{0};  // how many of each
std::atomic<uint64_t> dropped{0};
// The clock in this step of each world, for the stages; 0 when nothing has a start time.
int64_t now = 0, predicted_now = 0, client_now = 0;
struct Predicted {
    KilnEntity entity;
    Sent sent;
};
std::vector<Predicted> predicted;  // what the prediction's places hold; a player or two, on the main thread
// Where a client's world keeps the time of the picture it draws (sigdb playeranim.draw_time): between two steps of its clock. 0: not known here.
int64_t view_kind = 0, view_time = 0;
constexpr uint8_t kViewOfClient = 2;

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

struct Slot {
    const char* component = nullptr;
    bool written = false;  // the program must write it
    int32_t list = -1, index = -1;
};
enum Whose { kPlayers, kCreaturesToo, kAll };
struct Part {
    uint32_t kind;  // the world the stage runs in (a PREDICTION one takes the CLIENT directory's index)
    const char* program;
    uint32_t contract;
    int32_t stage;
    KilnWrapStageFn fn;
    Slot from, to;
    Whose whose = kPlayers;
    bool only_timed = false;  // for the starts alone
    KilnHandle wrap = 0;
    std::atomic<bool> on{false};
    bool failed = false;
};

struct Run {
    KilnGameSlice* slice;
    const Part* part;
    uint32_t rows;  // from the first to the last one with work
};

uint8_t* slot(const Run& run, const uint64_t* iter, const Slot& of, size_t expected) {
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* data = static_cast<uint8_t*>(world->game_slice_slot(run.slice, iter, of.list, of.index, &size, &writable));
    return data && (!size || size == expected) ? data : nullptr;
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
                const Number& number = h->numbers[i];
                const bool timed = ids.progress_of(number.id) != 0;
                if (!plays && !timed) continue;
                if (std::any_of(want, want + count, [&](const Request& r) { return r.id == number.id; })) continue;
                want[count++] = {number.id, timed ? travel(number.start, now) : number.value, plays ? kNoEnd : h->until};
            }
        }
    return count;
}

// After actor_animation, server: the requests of a player whose pose plays or fades, and nobody else's. actor_simulation_start begins and ends
// the sequences earlier in the same step, and the game clears all four places at each beginning and each end.
uint32_t KILN_CALL request_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    if (!is_player(e)) return 0;
    const Run& run = *static_cast<Run*>(user);
    uint8_t* actor = slot(run, iter, run.part->to, layout.actor_size);
    if (!actor) return 0;
    Request want[2 * KILN_PA_POSE_NUMBERS];
    const size_t count = wants(find(e), actor, want, std::size(want));
    uint8_t next[kMaxRequests * 32];
    const size_t bytes = layout.request_count * layout.request_size;
    std::memcpy(next, actor + layout.requests, bytes);
    uint32_t lost = 0;
    if (set_requests(next, layout, ids, want, count, &lost)) {
        world->game_slice_mark(run.slice, iter, run.part->to.list, run.part->to.index);
        std::memcpy(actor + layout.requests, next, bytes);
    }
    if (lost) dropped.fetch_add(lost, std::memory_order_relaxed);
    return 0;
}

// After locomotion_animation, server: a creature's start, while its sequence plays and as long as its picture fades. The game empties the places in
// every step, so nothing has to be taken back. The sequence that plays comes first: the same one again has the new start.
void creature_one(const Run& run, uint64_t* iter, KilnEntity e) {
    Player* creature = find(e);
    if (!creature) return;
    creature->sent.count = 0;
    const uint8_t* actor = slot(run, iter, run.part->from, layout.actor_size);
    uint8_t* input = actor ? slot(run, iter, run.part->to, layout.input_size) : nullptr;
    if (!input) return;
    KilnPaSequence active{};
    const bool plays_any = playback::active_sequence(actor, layout.actor_size, &active);
    bool wrote = false;
    for (const bool plays : {true, false})
        for (auto h = creature->held.rbegin(); h != creature->held.rend(); ++h) {
            if ((plays_any && same(h->sequence, active)) != plays || (!plays && !h->seen)) continue;
            h->seen = true;
            for (uint32_t i = 0; i < h->count; ++i) {
                const uint32_t id = h->numbers[i].id;
                const float start = travel(h->numbers[i].start, now);
                const auto* clock = ids.clock_for(id);
                if (!clock) continue;
                const bool put = put_one(input + layout.places, layout, clock->progress, progress(start, now, clock->part), plays);
                if (put) creature->sent.add(id, start);
                wrote |= put;
                if (!put && plays) dropped.fetch_add(1, std::memory_order_relaxed);
            }
        }
    if (wrote) world->game_slice_mark(run.slice, iter, run.part->to.list, run.part->to.index);
}

// What an entity's places hold in the world the stage runs in; null when nothing is known of it.
Sent* sent_of(const Part& part, KilnEntity e, bool make) {
    if (part.kind == KILN_WORLD_SERVER) {
        Player* p = find(e);
        return p ? &p->sent : nullptr;
    }
    const auto it = std::find_if(predicted.begin(), predicted.end(), [&](const Predicted& p) { return p.entity == e; });
    if (it != predicted.end()) return &it->sent;
    return make ? &predicted.emplace_back(Predicted{e, {}}).sent : nullptr;
}

// Before and after locomotion_animation, in the server world and the player's own prediction.
uint32_t KILN_CALL around_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    const Run& run = *static_cast<Run*>(user);
    if (!is_player(e)) {
        if (run.part->whose == kCreaturesToo) creature_one(run, iter, e);
        return 0;
    }
    if (run.part->stage == KILN_WRAP_BEFORE) {
        if (uint8_t* input = slot(run, iter, run.part->to, layout.input_size)) take_out(input + layout.places, layout, ids);
        return 0;
    }
    if (Sent* before = sent_of(*run.part, e, false)) before->count = 0;
    const uint8_t* actor = slot(run, iter, run.part->from, layout.actor_size);
    if (!actor) return 0;
    bool any = false;
    for (size_t i = 0; i < layout.request_count; ++i) any |= ids.has(load_at<uint32_t>(actor + layout.requests + i * layout.request_size + layout.request_id));
    uint8_t* input = any ? slot(run, iter, run.part->to, layout.input_size) : nullptr;
    if (!input) return 0;
    uint32_t lost = 0;
    const bool server = run.part->kind == KILN_WORLD_SERVER;
    put_in(input + layout.places, actor + layout.requests, layout, ids, server ? now : predicted_now, sent_of(*run.part, e, true), &lost);
    // server_to_network_animation_graph_input compares bytes; the component has no tracker of its own
    world->game_slice_mark(run.slice, iter, run.part->to.list, run.part->to.index);
    if (lost) dropped.fetch_add(lost, std::memory_order_relaxed);
    return 0;
}

// Before and after server_to_network_animation_graph_input, in the same two worlds. The game copies the whole input, and marks it as changed, only
// when a byte differs, so the seconds would be sent in every step.
uint32_t KILN_CALL sending_one(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    const Run& run = *static_cast<Run*>(user);
    const Sent* sent = sent_of(*run.part, e, false);
    if (!sent || !sent->count) return 0;
    uint8_t* network = slot(run, iter, run.part->to, layout.network_size);
    if (!network) return 0;
    if (run.part->stage == KILN_WRAP_AFTER) after_sending(network + layout.network_places, layout, ids, *sent);
    else if (const uint8_t* server = slot(run, iter, run.part->from, layout.input_size))
        before_sending(network + layout.network_places, server + layout.places, layout, ids, *sent);
    return 0;
}

// The time of the picture a client's slice is for: what the game's own nodes count with there (GameplayStateProgression). It moves with every
// picture, the clock in 60ths of a second. The clock's when it is not where the sigdb says, or says something else.
int64_t drawn_at(const KilnGameSlice* slice) {
    if (!view_time || !slice->program_ctx) return client_now;
    const auto* view = load_at<const uint8_t*>(reinterpret_cast<const uint8_t*>(slice->program_ctx));
    if (!view || view[view_kind] != kViewOfClient) return client_now;
    const auto time = load_at<int64_t>(view + view_time);
    constexpr int64_t kApart = 10'000'000'000;
    return !client_now || (time > client_now - kApart && time < client_now + kApart) ? time : client_now;
}

// After network_to_client_animation_graph_input, a client's world: every entity that came from the server, a player or a creature. The game copies
// their inputs anew for every picture, and gives them on to the children after it.
uint32_t KILN_CALL client_one(uint64_t* iter, uint32_t, KilnEntity, void* user) {
    const Run& run = *static_cast<Run*>(user);
    if (uint8_t* input = slot(run, iter, run.part->to, layout.client_size)) count_up(input + layout.client_places, layout, ids, drawn_at(run.slice));
    return 0;
}

// Whether a part has work on an entity: around the sending on those whose places hold a start, else on every player and the creatures that are held.
bool concerns(const Part& part, KilnEntity e) {
    if (part.whose == kAll) return true;
    if (part.only_timed) {
        const Sent* sent = sent_of(part, e, false);
        return sent && sent->count;
    }
    return is_player(e) || (part.whose == kCreaturesToo && creatures.load(std::memory_order_relaxed) && find(e));
}

// How many of a slice's rows have to be walked, from its first: the game's iterator costs two calls for each, reading the ids nearly nothing, and
// one creature on the clock must not make the server walk all of them.
uint32_t rows_of(const Part& part, const KilnGameSlice& slice) {
    if (part.whose == kAll || !slice.entity_ids || slice.entity_stride < 4) return slice.count;
    if (part.only_timed && (part.kind == KILN_WORLD_SERVER ? players.empty() : predicted.empty())) return 0;
    const auto* base = reinterpret_cast<const uint8_t*>(slice.entity_ids);
    uint32_t rows = slice.count;
    while (rows && !concerns(part, load_at<uint32_t>(base + static_cast<size_t>(rows - 1) * slice.entity_stride))) --rows;
    return rows;
}

template<KilnSliceEntityFn one> uint32_t KILN_CALL each_row(uint64_t* iter, uint32_t row, KilnEntity e, void* user) {
    const Run& run = *static_cast<Run*>(user);
    if (concerns(*run.part, e)) one(iter, row, e, user);
    return row + 1 >= run.rows;
}
template<KilnSliceEntityFn one> void KILN_CALL each(KilnGameSlice* slice, void* user) {
    const auto* part = static_cast<const Part*>(user);
    if (!slice || !slice->count) return;
    Run run{slice, part, rows_of(*part, *slice)};
    if (run.rows) world->game_slice_iterate(slice, &each_row<one>, &run);
}
constexpr KilnWrapStageFn request_stage = &each<&request_one>, around_stage = &each<&around_one>, sending_stage = &each<&sending_one>,
                          client_stage = &each<&client_one>;

constexpr uint32_t kActorAnimation = 0xbf5abdf2, kLocomotionAnimation = 0xd318945f, kSending = 0x1f550b9b, kReceiving = 0x1f5be8e4;
constexpr const char* kSendingName = "server_to_network_animation_graph_input";
Part parts[] = {
    {KILN_WORLD_SERVER, "actor_animation", kActorAnimation, KILN_WRAP_AFTER, request_stage, {}, {kActor, true}},
    {KILN_WORLD_SERVER, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_BEFORE, around_stage, {kActor}, {kInput, true}},
    {KILN_WORLD_SERVER, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_AFTER, around_stage, {kActor}, {kInput, true}, kCreaturesToo},
    {KILN_WORLD_SERVER, kSendingName, kSending, KILN_WRAP_BEFORE, sending_stage, {kInput}, {kNetwork, true}, kCreaturesToo, true},
    {KILN_WORLD_SERVER, kSendingName, kSending, KILN_WRAP_AFTER, sending_stage, {kInput}, {kNetwork, true}, kCreaturesToo, true},
    {KILN_WORLD_PREDICTION, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_BEFORE, around_stage, {kActor}, {kInput, true}},
    {KILN_WORLD_PREDICTION, "locomotion_animation", kLocomotionAnimation, KILN_WRAP_AFTER, around_stage, {kActor}, {kInput, true}},
    {KILN_WORLD_PREDICTION, kSendingName, kSending, KILN_WRAP_BEFORE, sending_stage, {kInput}, {kNetwork, true}, kPlayers, true},
    {KILN_WORLD_PREDICTION, kSendingName, kSending, KILN_WRAP_AFTER, sending_stage, {kInput}, {kNetwork, true}, kPlayers, true},
    {KILN_WORLD_CLIENT, "network_to_client_animation_graph_input", kReceiving, KILN_WRAP_AFTER, client_stage, {}, {kClient, true}, kAll, true},
};
// What is lost with a stage: all of it; the free places in the prediction; what keeps the seconds from the network; the picture's seconds.
enum Loss { kNumbers, kPrediction, kSendingLoss, kPicture, kLosses };
Loss loss(const Part& part) {
    if (part.fn == client_stage) return kPicture;
    if (part.fn == sending_stage) return kSendingLoss;
    return part.kind == KILN_WORLD_SERVER ? kNumbers : kPrediction;
}
std::string lost_why[kLosses];  // the first reason of each
std::mutex why_mu;              // status asks from any thread, and in a hosted game the server's Pre and the client's both write
bool is_off() {
    std::lock_guard lock(why_mu);
    return !lost_why[kNumbers].empty();
}

bool wanted(const Part& part) {
    if (part.only_timed && ids.timed.empty()) return false;
    return !ids.own.empty() || (part.whose != kPlayers && !ids.creature.empty());
}

bool world_has_stages() {
    return world && world->header.size >= offsetof(KilnWorldApi, game_slice_mark) + sizeof(world->game_slice_mark) && world->game_program_find &&
           world->game_program_contract && world->game_program_list && world->game_program_wrap && world->game_wrap_info && world->game_slice_iterate &&
           world->game_slice_slot && world->game_slice_mark;
}

const char* bare(const char* component) { return std::strrchr(component, ':') + 1; }

bool find_component(uint32_t directory, int32_t index, Slot* of) {
    for (int32_t l : {KILN_GAME_LIST_WRITE, KILN_GAME_LIST_READ}) {
        if (of->written && l != KILN_GAME_LIST_WRITE) break;
        KilnStr names[64]{};
        const int32_t n = std::min<int32_t>(world->game_program_list(directory, index, l, names, 64), 64);
        for (int32_t i = 0; i < n; ++i) {
            const std::string_view name(names[i].ptr, names[i].len);
            if (name != of->component && name != bare(of->component)) continue;
            of->list = l;
            of->index = i;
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
    {
        std::lock_guard lock(why_mu);
        std::string& first = lost_why[loss(part)];
        if (!first.empty()) return;
        first = text;
    }
    switch (loss(part)) {
        case kNumbers:
            say(KILN_LOG_WARN, "playeranim: the numbers of mods' poses are off: " + text + ". They play with every number at 0");
            return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, text);
        case kPicture:
            say(KILN_LOG_WARN, "playeranim: this client cannot count the time of poses and creatures' sequences on the server's clock: " + text +
                                   ". They stand still on its screen, at their first picture");
            if (!is_off()) report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "what plays on the server's clock stands still on this client: " + text);
            return;
        case kSendingLoss:
            return say(KILN_LOG_WARN, "playeranim: poses and creatures' sequences on the server's clock are sent in every step: " + text +
                                          ". They look right, a little less smooth");
        default:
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
        for (Slot* of : {&part.from, &part.to})
            if (of->component && !find_component(directory, index, of)) return fail(part, std::string("it does not take ") + bare(of->component) + " on this build");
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
    return !fades(h) || std::none_of(h.numbers, h.numbers + h.count, [](const Number& n) { return ids.progress_of(n.id) != 0; });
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

const Timed* Ids::clock_for(uint32_t start) const {
    if (!(filter >> (start & 63) & 1)) return nullptr;
    const auto it = std::lower_bound(timed.begin(), timed.end(), start, [](const Timed& t, uint32_t key) { return t.start < key; });
    return it != timed.end() && it->start == start ? &*it : nullptr;
}

std::vector<uint32_t> Ids::one_clock_each() {
    std::vector<uint32_t> differ;
    std::stable_sort(timed.begin(), timed.end(), [](const Timed& a, const Timed& b) { return a.start < b.start; });
    size_t kept = 0;
    for (const Timed& t : timed) {
        if (!kept || timed[kept - 1].start != t.start) {
            timed[kept++] = t;
            continue;
        }
        ClipPart& part = timed[kept - 1].part;
        if (part == ClipPart{}) part = t.part;
        else if (t.part != ClipPart{} && t.part != part) differ.push_back(t.start);
    }
    timed.resize(kept);
    return differ;
}

uint32_t Ids::progress_of(uint32_t start) const {
    const auto* t = clock_for(start);
    return t ? t->progress : 0;
}

namespace {
constexpr uint32_t kSmallest = 0x00800000;  // the smallest normal float's bits
int64_t floor_mod(int64_t a, int64_t b) {
    const int64_t r = a % b;
    return r < 0 ? r + b : r;
}
}  // namespace

float travel(int64_t start, int64_t at) {
    constexpr int64_t kFar = INT64_MAX / 4;
    int64_t begins = std::clamp(start, -kFar, kFar) / kMilli;
    const int64_t clock = std::clamp(at, -kFar, kFar) / kMilli;
    // whole days, so that the value stays the same from one step to the next
    if (const int64_t oldest = clock - (kRound - 2 * kDay); begins < oldest) begins += (oldest - begins + kDay - 1) / kDay * kDay;
    if (const int64_t newest = clock + kDay; begins > newest) begins -= (begins - newest + kDay - 1) / kDay * kDay;
    return std::bit_cast<float>(kSmallest + static_cast<uint32_t>(floor_mod(begins, kRound)));
}

float progress(float travelling, int64_t at, const ClipPart& part) {
    const uint32_t bits = std::bit_cast<uint32_t>(travelling);
    if (at <= 0 || bits < kSmallest || bits - kSmallest >= kRound) return part.second(0);
    const int64_t gone = floor_mod(at - static_cast<int64_t>(bits - kSmallest) * kMilli, kRound * kMilli);
    return part.second(gone > (kRound - kDay - kDay / 2) * kMilli ? 0.0 : double(gone) / 1e9);  // up to a day ahead
}

void Sent::add(uint32_t id, float value) {
    for (uint32_t i = 0; i < count; ++i)
        if (starts[i].id == id) return;
    if (count < std::size(starts)) starts[count++] = {id, value};
}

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
    const auto same_places = [&](const char* name, size_t* size, size_t* at) {
        size_t element = 0, count = 0;
        const Type* t = db.get(name);
        if (!t || array(db, t, "animationInputs.floatInputs", at, &element, &count) != place || count != l.place_count) {
            *why = std::string("the float inputs of ") + bare(name) + " look different on this build";
            return false;
        }
        *size = t->size;
        return true;
    };
    if (!same_places(kNetwork, &l.network_size, &l.network_places) || !same_places(kClient, &l.client_size, &l.client_places)) return false;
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

void put_in(uint8_t* places, const uint8_t* requests, const Layout& l, const Ids& of, int64_t at, Sent* sent, uint32_t* lost) {
    for (size_t k = 0; k < 2 * l.request_count; ++k) {
        const uint8_t* request = requests + k % l.request_count * l.request_size;
        const uint32_t id = load_at<uint32_t>(request + l.request_id);
        const bool fades = k >= l.request_count;  // the numbers of the pose that plays go first
        if (!of.has(id) || (load_at<int64_t>(request + l.request_end) != kNoEnd) != fades) continue;
        const auto value = load_at<float>(request + l.request_value);
        const auto* timed = of.clock_for(id);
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
        store_at(places + to * l.place_size + l.place_id, timed ? timed->progress : id);
        store_at(places + to * l.place_size + l.place_value, timed ? progress(value, at, timed->part) : value);
        if (timed && sent) sent->add(id, value);
    }
}

bool put_one(uint8_t* places, const Layout& l, uint32_t id, float value, bool over) {
    for (size_t i = 0; i < l.place_count; ++i) {
        uint8_t* place = places + i * l.place_size;
        const uint32_t there = load_at<uint32_t>(place + l.place_id);
        if (there && there != id) continue;
        if (there && !over) return true;
        store_at(place + l.place_id, id);
        store_at(place + l.place_value, value);
        return true;
    }
    return false;
}

void before_sending(uint8_t* network, const uint8_t* server, const Layout& l, const Ids& of, const Sent& sent) {
    for (size_t i = 0; i < l.place_count; ++i) {
        uint8_t* last = network + i * l.place_size;
        const uint8_t* next = server + i * l.place_size;
        const uint32_t id = load_at<uint32_t>(next + l.place_id);
        if (!id) return;
        for (uint32_t k = 0; k < sent.count; ++k)
            if (id == of.progress_of(sent.starts[k].id) && load_at<uint32_t>(last + l.place_id) == sent.starts[k].id &&
                !std::memcmp(last + l.place_value, &sent.starts[k].value, 4))
                std::memcpy(last, next, l.place_size);
    }
}

void after_sending(uint8_t* network, const Layout& l, const Ids& of, const Sent& sent) {
    for (size_t i = 0; i < l.place_count; ++i) {
        uint8_t* place = network + i * l.place_size;
        const uint32_t id = load_at<uint32_t>(place + l.place_id);
        if (!id) return;
        for (uint32_t k = 0; k < sent.count; ++k)
            if (id == of.progress_of(sent.starts[k].id)) {
                store_at(place + l.place_id, sent.starts[k].id);
                store_at(place + l.place_value, sent.starts[k].value);
                break;
            }
    }
}

void count_up(uint8_t* places, const Layout& l, const Ids& of, int64_t at) {
    for (size_t i = 0; i < l.place_count; ++i) {
        uint8_t* place = places + i * l.place_size;
        const uint32_t id = load_at<uint32_t>(place + l.place_id);
        if (!id) return;
        const auto* timed = of.clock_for(id);
        if (!timed) continue;
        store_at(place + l.place_id, timed->progress);
        store_at(place + l.place_value, progress(load_at<float>(place + l.place_value), at, timed->part));
    }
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

bool can_count(std::string* why) {
    if (!layout_why.empty()) return *why = layout_why, false;
    if (!world_has_stages()) return *why = "kiln.world has no program wraps here", false;
    // kiln.world decides both rows when it starts, before any resource is served
    const bool client = api && api->side && api->side() == KILN_SIDE_CLIENT;
    for (const char* row : {"systems.wraps", "systems.wraps.client"}) {
        KilnCapRow is{};
        is.size = sizeof is;
        if ((!client && std::string_view(row) != "systems.wraps") || !caps || !caps->find || caps->find(str(row), &is) != KILN_OK) continue;
        if (is.state == KILN_CAP_UNAVAILABLE) return *why = std::string(row) + " is off: " + std::string(is.text.ptr ? is.text.ptr : "", is.text.ptr ? is.text.len : 0), false;
    }
    return true;
}

void use(Ids of) {
    ids = std::move(of);
    ids.filter = 0;
    for (const Timed& t : ids.timed) ids.filter |= uint64_t{1} << (t.start & 63);
    view_kind = view_time = 0;
    if (!ids.timed.empty() && api && api->side && api->side() == KILN_SIDE_CLIENT) {
        int64_t kind = 0, time = 0;
        if (api->feature && api->constant && api->feature(str("playeranim.draw_time")) && api->constant(str("playeranim/view.kind"), &kind) == KILN_OK &&
            api->constant(str("playeranim/view.time"), &time) == KILN_OK && kind > 0 && kind < 0x1000 && time > 0 && time < 0x1000 && time % 8 == 0)
            view_kind = kind, view_time = time;
        else
            say(KILN_LOG_INFO, "playeranim: the time of the picture is not where Kiln knows it on this build: what plays on the server's clock moves 60 times a second");
    }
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
    now = ids.timed.empty() ? 0 : playback::clock();
    for (Part& p : parts)
        if (p.kind == KILN_WORLD_SERVER && wanted(p)) follow(p);
    if (is_off()) return clear_all();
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

namespace {
int64_t clock_of(const KilnTickInfo* tick) {
    return tick && !ids.timed.empty() && tick->clock_period > 0 ? tick->clock_period * static_cast<int64_t>(tick->clock) : 0;
}
}  // namespace

void client_pre(const KilnTickInfo* tick) {
    if ((ids.own.empty() && ids.creature.empty()) || !layout_why.empty()) return;
    client_now = predicted_now = clock_of(tick);  // the prediction's own Pre comes before its steps
    predicted.clear();
    for (Part& p : parts)
        if (p.kind != KILN_WORLD_SERVER && wanted(p)) follow(p);
}

void prediction_pre(const KilnTickInfo* tick) {
    if (const int64_t at = clock_of(tick)) predicted_now = at;
}

KilnResult KILN_CALL pose_numbers(const KilnPaTarget* target, const KilnPaSequence* sequence, const KilnPaNumber* numbers, uint32_t count) {
    if (!target || !sequence || !sequence->id || count > KILN_PA_POSE_NUMBERS || (count && !numbers)) return KILN_ERR_INVALID_ARGUMENT;
    if (const auto rc = playback::still(target); rc != KILN_OK) return rc;
    const bool to_player = is_player(target->entity);
    if (!layout_why.empty() || is_off()) return KILN_ERR_UNAVAILABLE;
    Number given[KILN_PA_POSE_NUMBERS]{};
    for (uint32_t i = 0; i < count; ++i) {
        constexpr double kFar = 4.6e9;  // seconds; as nanoseconds they fit
        const double value = numbers[i].value;
        given[i].id = numbers[i].id == KILN_PA_NUMBER_START ? playback::start_number(sequence->id) : numbers[i].id;
        if (!(to_player ? ids.has(given[i].id) : given[i].id && std::binary_search(ids.creature.begin(), ids.creature.end(), given[i].id)) || !std::isfinite(value))
            return KILN_ERR_INVALID_ARGUMENT;
        if (ids.progress_of(given[i].id)) given[i].start = std::llround(std::clamp(value, -kFar, kFar) * 1e9);
        else if (given[i].value = static_cast<float>(value); !std::isfinite(given[i].value)) return KILN_ERR_INVALID_ARGUMENT;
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
        player = &*players.insert(at, Player{*target, {}, {}});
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
    const bool off = is_off();
    std::lock_guard lock(why_mu);
    Status s{"unused", {}, ids.own.size() + ids.creature.size(), held.load(), creatures.load(), dropped.load(std::memory_order_relaxed)};
    if (!layout_why.empty() || off) s.state = "off", s.reason = layout_why.empty() ? lost_why[kNumbers] : layout_why;
    else if (!ids.own.empty() || !ids.creature.empty()) {
        const auto on = [](uint32_t kind) {
            const auto of = [&](const Part& p) { return p.kind == kind && wanted(p); };
            return std::any_of(std::begin(parts), std::end(parts), [&](const Part& p) { return of(p) && p.on; }) &&
                   std::all_of(std::begin(parts), std::end(parts), [&](const Part& p) { return !of(p) || p.on || p.failed; });
        };
        s.state = on(KILN_WORLD_SERVER) || on(KILN_WORLD_PREDICTION) || on(KILN_WORLD_CLIENT) ? "on" : "waiting";
        for (const Loss of : {kPicture, kPrediction, kSendingLoss})
            if (s.reason.empty()) s.reason = lost_why[of];
    }
    return s;
}

}  // namespace kpa::numbers
