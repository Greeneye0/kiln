// SPDX-License-Identifier: MIT
// The numbers a player's pose reads (numbers.cpp), against a small copy of the game's step: the Actor's four requests, the 16 float
// places, who fills them in which order, and who reads them how. No game process.
#include "../numbers.cpp"

#include <iostream>
#include <map>

using namespace kpa;
namespace n = kpa::numbers;

namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::cout << (ok ? "PASS " : "FAIL ") << what << "\n";
    failures += !ok;
}

// ---- the game's types, with members around them so that no offset is 0 by chance ----

constexpr size_t kPlaying = 8, kSequenceAt = 16, kRequestsAt = 0x48, kActorSize = 0x100, kPlacesAt = 0x18, kInputSize = 0xc0;

Type type(std::string name, uint32_t kind, uint32_t size) {
    Type t;
    t.name = std::move(name);
    t.hash = fnv1a(t.name);
    t.kind = kind;
    t.size = size;
    return t;
}
Type strukt(std::string name, uint32_t size, std::vector<std::tuple<std::string, std::string, uint64_t>> fields, std::string base = "") {
    Type t = type(std::move(name), K_STRUCT, size);
    t.has_fields = true;
    for (auto& [field, of, at] : fields) t.fields.push_back({field, of, true, at, nullptr});
    if (!base.empty()) t.inner = std::move(base), t.has_inner = true;
    return t;
}
Type array_of(std::string name, std::string element, uint32_t count, uint32_t size) {
    Type t = type(std::move(name), K_STATIC_ARRAY, size);
    t.count = count;
    t.inner = std::move(element);
    t.has_inner = true;
    return t;
}
void types(TypeDb& db, uint32_t requests = 4, bool with_end = true) {
    db.add(type("u32", K_U32, 4));
    db.add(type("f32", K_F32, 4));
    db.add(type("keen::Time", K_S64, 8));
    db.add(strukt("Request0", 16, {{"hash", "u32", 0}, {with_end ? "endTime" : "until", "keen::Time", 8}}));
    db.add(strukt("Request", 24, {{"value", "f32", 16}}, "Request0"));
    db.add(array_of("Requests", "Request", requests, requests * 24));
    db.add(strukt("Action", 0x18 + requests * 24, {{"animationFloatInputRequests", "Requests", 0x18}}));
    db.add(strukt("keen::ecs::Actor", kActorSize, {{"currentServerAction", "Action", kRequestsAt - 0x18}}));
    db.add(strukt("Place0", 4, {{"hash", "u32", 0}}));
    db.add(strukt("Place", 8, {{"value", "f32", 4}}, "Place0"));
    db.add(array_of("Places", "Place", 16, 128));
    db.add(strukt("Inputs", 136, {{"floatInputs", "Places", 8}}));
    db.add(strukt("keen::ecs::ServerAnimationGraphInput", kInputSize, {{"animationInputs", "Inputs", kPlacesAt - 8}}));
    db.finish();
}

// ---- the world ----

struct Body {
    Bytes actor = Bytes(kActorSize), input = Bytes(kInputSize);
    uint32_t generation = 1, layout = 9;
    KilnPaSequence pending{};
    int actor_marks = 0, input_marks = 0;
    KilnPaSequence active() const {
        KilnPaSequence s{};
        if (actor[kPlaying]) std::memcpy(&s, actor.data() + kSequenceAt, sizeof s);
        return s;
    }
    void play(KilnPaSequence s) {  // the game clears the four requests with every beginning and every end
        actor[kPlaying] = s.id != 0;
        std::memcpy(actor.data() + kSequenceAt, &s, sizeof s);
        std::memset(request(0), 0, 4 * 24);
    }
    uint8_t* request(int i) { return actor.data() + kRequestsAt + i * 24; }
    void ask(int i, uint32_t id, float value, int64_t end) {  // a request of the game's own sequence
        std::memset(request(i), 0, 24);
        std::memcpy(request(i), &id, 4);
        std::memcpy(request(i) + 8, &end, 8);
        std::memcpy(request(i) + 16, &value, 4);
    }
    int requests_of(uint32_t id) {
        int found = 0;
        for (int i = 0; i < 4; ++i) found += n::load_at<uint32_t>(request(i)) == id;
        return found;
    }
};
std::map<KilnEntity, Body> server, client;  // the client's: the players it predicts
constexpr int64_t kStep = 100'000'000;  // a step of the clock, in nanoseconds
int64_t now = 1'000 * kStep;
int no_space = 0;  // the game's "[animation] No space for animation graph float input"
bool predicting = true, unreadable = false, no_clock = false;

struct Wrap {
    uint32_t kind;
    std::string program;
    int32_t stage;
    KilnWrapStageFn fn;
    void* user;
    uint32_t state = KILN_WRAP_PENDING, disabled = KILN_WRAP_OK;
    std::string detail;
};
std::map<KilnHandle, Wrap> wraps;
struct Program {
    const char* name;
    uint32_t contract;
    std::vector<const char*> read, write;
};
std::vector<Program> programs;
KilnResult wrap_answer = KILN_OK;
std::string logged;
std::map<std::string, std::pair<uint32_t, std::string>> rows;

int32_t KILN_CALL program_find(uint32_t, KilnStr name) {
    for (size_t i = 0; i < programs.size(); ++i)
        if (std::string_view(name.ptr, name.len) == programs[i].name) return static_cast<int32_t>(i);
    return -1;
}
KilnResult KILN_CALL program_contract(uint32_t, int32_t i, uint32_t* out, char*, uint32_t, uint32_t* len) {
    *out = programs[i].contract;
    *len = 100;
    return KILN_ERR_BUFFER_TOO_SMALL;
}
int32_t KILN_CALL program_list(uint32_t, int32_t i, int32_t list, KilnStr* names, uint32_t cap) {
    const auto* of = list == KILN_GAME_LIST_READ ? &programs[i].read : list == KILN_GAME_LIST_WRITE ? &programs[i].write : nullptr;
    if (!of) return 0;
    for (size_t k = 0; k < of->size() && k < cap; ++k) names[k] = n::str((*of)[k]);
    return static_cast<int32_t>(of->size());
}
KilnResult KILN_CALL program_wrap(KilnOwner, uint32_t kind, int32_t i, int32_t stage, int32_t, KilnWrapStageFn fn, void* user, KilnHandle* out) {
    if (wrap_answer != KILN_OK) return wrap_answer;
    *out = wraps.size() + 1;
    wraps[*out] = {kind, programs[i].name, stage, fn, user, KILN_WRAP_PENDING, KILN_WRAP_OK, {}};
    return KILN_OK;
}
KilnResult KILN_CALL wrap_info(KilnHandle h, KilnGameWrapInfo* out) {
    const auto it = wraps.find(h);
    if (it == wraps.end()) return KILN_ERR_NOT_FOUND;
    out->state = it->second.state;
    out->disabled = it->second.disabled;
    std::snprintf(out->detail, sizeof out->detail, "%s", it->second.detail.c_str());
    return KILN_OK;
}

struct Slice {
    std::map<KilnEntity, Body>* bodies;
    const Program* program;
    KilnEntity at = 0;
};
KilnResult KILN_CALL slice_iterate(KilnGameSlice* s, KilnSliceEntityFn each, void* user) {
    auto& slice = *static_cast<Slice*>(s->internal);
    uint32_t row = 0;
    uint64_t iter = 0;
    for (auto& [e, body] : *slice.bodies) {
        slice.at = e;
        each(&iter, row++, e, user);
    }
    return KILN_OK;
}
const char* named(const Slice& slice, int32_t list, int32_t i) {
    return (list == KILN_GAME_LIST_WRITE ? slice.program->write : slice.program->read)[i];
}
void* KILN_CALL slice_slot(KilnGameSlice* s, const uint64_t*, int32_t list, int32_t i, uint32_t* size, uint8_t*) {
    auto& slice = *static_cast<Slice*>(s->internal);
    Body& body = slice.bodies->at(slice.at);
    Bytes& bytes = std::string_view(named(slice, list, i)) == "Actor" ? body.actor : body.input;
    *size = static_cast<uint32_t>(bytes.size());
    return bytes.data();
}
KilnResult KILN_CALL slice_mark(KilnGameSlice* s, const uint64_t*, int32_t list, int32_t i) {
    auto& slice = *static_cast<Slice*>(s->internal);
    if (list != KILN_GAME_LIST_WRITE) return KILN_ERR_INVALID_ARGUMENT;
    Body& body = slice.bodies->at(slice.at);
    ++(std::string_view(named(slice, list, i)) == "Actor" ? body.actor_marks : body.input_marks);
    return KILN_OK;
}
const void* KILN_CALL component(KilnEntity e, uint32_t, uint32_t* size) {
    const auto it = server.find(e);
    if (it == server.end()) return nullptr;
    *size = kActorSize;
    return it->second.actor.data();
}

void stages(uint32_t kind, const char* program, int32_t stage, std::map<KilnEntity, Body>& bodies) {
    std::vector<uint32_t> entities;
    for (const auto& [e, body] : bodies) entities.push_back(e);
    Slice slice{&bodies, &programs[program_find(kind, n::str(program))]};
    KilnGameSlice s{};
    s.size = sizeof s;
    s.count = static_cast<uint32_t>(entities.size());
    s.entity_ids = entities.data();
    s.entity_stride = 4;
    s.internal = &slice;
    for (auto& [h, w] : wraps)
        if (w.kind == kind && w.program == program && w.stage == stage && w.state == KILN_WRAP_ACTIVE && w.disabled == KILN_WRAP_OK) w.fn(&s, w.user);
}

// The game's way of adding a number: the first empty place, no look at the ids.
void append(Body& b, uint32_t id, float value) {
    for (int i = 0; i < 16; ++i) {
        uint8_t* p = b.input.data() + kPlacesAt + i * 8;
        if (n::load_at<uint32_t>(p)) continue;
        std::memcpy(p, &id, 4);
        std::memcpy(p + 4, &value, 4);
        return;
    }
    ++no_space;
}
// And of reading one: the first with the id, up to the first empty place.
float number(const Body& b, uint32_t id, float none = -1) {
    for (int i = 0; i < 16; ++i) {
        const uint8_t* p = b.input.data() + kPlacesAt + i * 8;
        if (!n::load_at<uint32_t>(p)) break;
        if (n::load_at<uint32_t>(p) == id) return n::load_at<float>(p + 4);
    }
    return none;
}

constexpr uint32_t kDaytime = 0x3cda2798, kGliderTime = 0xac322f74;
bool hit = false;  // a hit adds its direction
int more = 0;      // numbers of a creature's own
void animate(uint32_t kind, std::map<KilnEntity, Body>& bodies) {
    const auto player = [](KilnEntity e) { return e <= kiln::entitystamp::kMaxPlayerId; };
    for (auto& [e, b] : bodies) {
        std::memset(b.input.data() + kPlacesAt, 0, 128);
        for (int i = 0; i < 4; ++i)
            if (const auto id = n::load_at<uint32_t>(b.request(i)); id && n::load_at<int64_t>(b.request(i) + 8) >= now)
                append(b, id, n::load_at<float>(b.request(i) + 16));
    }
    if (kind == KILN_WORLD_SERVER) stages(kind, "actor_animation", KILN_WRAP_AFTER, bodies);
    stages(kind, "locomotion_animation", KILN_WRAP_BEFORE, bodies);
    for (auto& [e, b] : bodies) {
        append(b, 1001, 1);
        append(b, kSpareFloats[1], 2);
        append(b, kSpareFloats[0], 3);
        for (uint32_t i = 3; i < (player(e) ? 13u : 11u + more); ++i) append(b, 1001 + i, static_cast<float>(i));  // 12 on a creature
        if (hit) append(b, kSpareFloats[2], 4);
        append(b, kGliderTime, 5);
    }
    stages(kind, "locomotion_animation", KILN_WRAP_AFTER, bodies);
    for (auto& [e, b] : bodies)
        if (player(e)) append(b, kDaytime, 6);
}

// One step: Pre, what was asked for begins, the server's animation, then the client's prediction with what the server sent.
void step(int count = 1) {
    while (count--) {
        now += kStep;
        for (auto& [h, w] : wraps)
            if (w.state == KILN_WRAP_PENDING) w.state = KILN_WRAP_ACTIVE;
        n::server_pre();
        for (auto& [e, b] : server)
            if (b.pending.id) b.play(b.pending), b.pending = {};
        animate(KILN_WORLD_SERVER, server);
        if (!predicting) continue;
        n::client_pre();
        for (auto& [e, b] : client)
            if (const auto it = server.find(e); it != server.end()) b.actor = it->second.actor;
        animate(KILN_WORLD_PREDICTION, client);
    }
}

constexpr uint32_t kSide = 501, kAhead = 502, kStart = 503, kBuckStart = 504, kShakeStart = 505;
constexpr KilnEntity kRider = 7, kOther = 8, kWolf = 5'000;
KilnPaSequence pose(int64_t time) { return {77, 1, time}; }
KilnPaSequence buck(int64_t time) { return {90, 1, time}; }  // a creature's, on the server's clock
KilnPaSequence shake(int64_t time) { return {91, 1, time}; }
KilnPaTarget target(KilnEntity e) { return {e, server.at(e).generation, 9, server.at(e).layout, 9}; }

KilnWorldApi world{};
KilnCapsApi caps{};
KilnApi api{};

void start(std::vector<uint32_t> spare = {kSpareFloats.begin(), kSpareFloats.end()}, uint32_t requests = 4, bool with_end = true) {
    n::players.clear();
    n::held = 0;
    n::dropped = 0;
    n::off_why.clear();
    n::prediction_why.clear();
    for (auto& p : n::parts) p.wrap = 0, p.on = false, p.failed = false;
    server.clear(), client.clear(), wraps.clear(), rows.clear(), logged.clear();
    programs = {{"actor_animation", 0xbf5abdf2, {"ActorInput"}, {"Actor", "ServerAnimationGraphInput"}},
                {"locomotion_animation", 0xd318945f, {"Player", "Actor"}, {"ClientLocomotion", "ServerAnimationGraphInput"}}};
    wrap_answer = KILN_OK;
    no_space = 0;
    hit = false;
    more = 0;
    predicting = true;
    TypeDb db;
    types(db, requests, with_end);
    n::bind(&api, 1, &world, &caps);
    n::load(db);
    std::sort(spare.begin(), spare.end());
    n::use({{kSide, kAhead, kStart}, {kStart}, spare, {kBuckStart, kShakeStart}});
    server[kRider], server[kOther], server[kWolf], client[kRider];
    step(2);
    no_space = 0;
}
KilnResult set(KilnEntity e, KilnPaSequence s, std::vector<KilnPaNumber> numbers) {
    const auto t = target(e);
    return n::pose_numbers(&t, &s, numbers.data(), static_cast<uint32_t>(numbers.size()));
}
bool only_the_game(Body& b) { return !b.requests_of(kSide) && !b.requests_of(kAhead) && !b.requests_of(kStart) && number(b, kSide) == -1 && number(b, kAhead) == -1; }

void layouts() {
    n::Layout l;
    std::string why;
    TypeDb db;
    types(db);
    check(n::read_layout(db, &l, &why) && l.requests == kRequestsAt && l.request_size == 24 && l.request_count == 4 && l.request_end == 8 &&
              l.request_value == 16 && l.places == kPlacesAt && l.place_size == 8 && l.place_count == 16 && l.place_value == 4,
          "the requests and the places are read from the game's types, inherited members too");
    TypeDb other;
    types(other, 4, false);
    check(!n::read_layout(other, &l, &why) && why == "the requests of Actor.currentServerAction look different on this build", "a renamed member turns it off with a reason");
}

void blended_pose() {
    start();
    Body& rider = server.at(kRider);
    step();
    check(no_space == 0 && rider.actor_marks == 0 && rider.input_marks == 0, "a player without a pose of numbers is not touched");
    rider.pending = pose(10);
    check(set(kRider, pose(10), {{kSide, 0.25f}, {kAhead, -0.5f}}) == KILN_OK, "numbers can be set for a pose that begins with the next step");
    step();
    check(number(rider, kSide) == 0.25f && number(rider, kAhead) == -0.5f, "the server's graph gets both in the pose's first step");
    check(number(client.at(kRider), kSide) == 0.25f && number(client.at(kRider), kAhead) == -0.5f, "the player's own screen gets both");
    check(no_space == 0 && number(rider, kDaytime) == 6 && number(rider, kGliderTime) == 5 && number(rider, 1001) == 1 && number(rider, 1013) == 12,
          "every number of the game's that somebody reads keeps its place");
    hit = true;
    step();
    check(no_space == 0 && number(rider, kAhead) == -0.5f && number(rider, kDaytime) == 6, "a hit adds one more, and all still fit");
    hit = false;
    const int actor_marks = rider.actor_marks;
    step(3);
    check(rider.actor_marks == actor_marks, "unchanged numbers are not written again");
    bool right = true;
    for (int i = 0; i < 30; ++i) {
        const float x = static_cast<float>(i) / 30;
        right &= set(kRider, pose(10), {{kSide, x}, {kAhead, -x}}) == KILN_OK;
        step();
        right &= number(rider, kSide) == x && number(client.at(kRider), kAhead) == -x && rider.requests_of(kSide) == 1;
    }
    check(right && no_space == 0, "30 changes in 30 steps each arrive, in one place");
    check(only_the_game(server.at(kOther)) && server.at(kOther).actor_marks == 0 && server.at(kWolf).actor_marks == 0, "nobody else is touched");
    check(set(kRider, pose(10), {}) == KILN_OK, "no numbers lets go of them");
    step();
    check(only_the_game(rider), "and they are gone in the next step");
}

void three_numbers() {
    start();
    Body& rider = server.at(kRider);
    rider.pending = pose(10);
    set(kRider, pose(10), {{kStart, 7}, {kSide, 0.25f}, {kAhead, -0.5f}});
    step();
    check(number(rider, kStart) == 7 && number(rider, kSide) == 0.25f && number(rider, kAhead) == -0.5f && number(rider, kDaytime) == 6 && no_space == 0,
          "two numbers and a start time fit beside all of the game's");
    hit = true;
    step();
    check(number(rider, kStart) == 7 && number(rider, kSide) == 0.25f && number(rider, kAhead) == -0.5f && number(rider, kDaytime) == 6 && no_space == 0, "on a hit too");
}

void start_time() {
    start();
    Body& rider = server.at(kRider);
    rider.pending = pose(10);
    check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, 100.5f}, {kSide, 0.25f}, {kAhead, -0.5f}}) == KILN_OK, "a start is given without knowing its id");
    step();
    check(number(rider, kStart) == 100.5f && number(client.at(kRider), kStart) == 100.5f && number(rider, kAhead) == -0.5f, "and arrives as the pose's own number");
    check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, 1}, {kStart, 2}}) == KILN_ERR_INVALID_ARGUMENT, "twice in two ways is still twice");
    rider.play({});
    step();
    check(number(rider, kStart) == 100.5f && number(client.at(kRider), kStart) == 100.5f && number(rider, kSide) == -1 && rider.requests_of(kSide) == 0,
          "after the pose its start stays for the fade, the others go");
    check(n::load_at<int64_t>(rider.request(0) + 8) == now + n::kFade && no_space == 0, "with an end of its own");
    const int marks = rider.actor_marks;
    step(4);
    check(number(rider, kStart) == 100.5f && rider.actor_marks == marks, "nothing is written while it fades");
    step(3);
    check(only_the_game(rider), "then it goes");
    // a hit in between
    rider.pending = pose(15);
    set(kRider, pose(15), {{KILN_PA_NUMBER_START, 150}});
    step(2);
    rider.play({88, 1, 15});
    rider.ask(0, 2001, 1, now + 100 * kStep);
    step();
    check(number(rider, kStart) == 150 && number(client.at(kRider), kStart) == 150 && number(rider, 2001) == 1, "it stays beside a number of the game's sequence too");
    // the game needs the places
    rider.pending = pose(20);
    set(kRider, pose(20), {{KILN_PA_NUMBER_START, 200}});
    step();
    rider.play({88, 1, 20});
    rider.ask(1, 2001, 1, now + 100 * kStep);
    rider.ask(2, 2002, 1, now + 100 * kStep);
    step();
    check(only_the_game(rider) && rider.requests_of(2001) == 1 && rider.requests_of(2002) == 1, "no fade when the game's sequence has two of the four");
    // the next pose needs them
    rider.pending = pose(30);
    set(kRider, pose(30), {{KILN_PA_NUMBER_START, 300}});
    step();
    rider.play({});
    step();
    check(number(rider, kStart) == 300, "the start fades");
    rider.pending = pose(31);
    set(kRider, pose(31), {{KILN_PA_NUMBER_START, 310}});
    step();
    check(number(rider, kStart) == 310 && rider.requests_of(kStart) == 1 && n::load_at<int64_t>(rider.request(0) + 8) == n::kNoEnd, "the same pose again takes the place over");
    rider.play({});
    step();
    rider.pending = pose(40);
    set(kRider, pose(40), {{kSide, 1}, {kAhead, 2}});
    step();
    check(number(rider, kStart) == 310 && number(rider, kSide) == 1 && number(rider, kAhead) == 2, "the start fades beside the next pose's numbers");
    rider.ask(3, 2001, 1, now + 100 * kStep);
    step();
    check(number(rider, kSide) == 1 && number(rider, kAhead) == 2 && rider.requests_of(2001) == 1 && n::dropped == 0,
          "a pose with other numbers has its places before the start that fades");
    // no clock
    start();
    Body& two = server.at(kRider);
    no_clock = true;
    two.pending = pose(10);
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, 5}});
    step();
    check(number(two, kStart) == 5, "a clock that cannot be read changes nothing while the pose plays");
    two.play({});
    step();
    no_clock = false;
    check(only_the_game(two), "and nothing fades after it");
}

void game_goes_first() {
    start();
    Body& rider = server.at(kRider);
    rider.pending = pose(10);
    set(kRider, pose(10), {{kSide, 0.25f}, {kAhead, -0.5f}});
    step();
    // the game starts a sequence of its own (a hit reaction), with numbers of its own
    rider.play({88, 1, 20});
    for (int i = 0; i < 4; ++i) rider.ask(i, 2001 + i, static_cast<float>(i), now + 100 * kStep);
    step();
    check(rider.requests_of(2001) == 1 && rider.requests_of(2004) == 1 && only_the_game(rider), "a sequence of the game's own has all four places");
    // while a pose plays, a request the game still has there stays
    start();
    Body& two = server.at(kRider);
    two.pending = pose(30);
    step();
    for (int i = 0; i < 3; ++i) two.ask(i, 2001 + i, static_cast<float>(i), now + 100 * kStep);
    set(kRider, pose(30), {{kSide, 0.25f}, {kAhead, -0.5f}});
    step();
    check(two.requests_of(2001) == 1 && two.requests_of(2003) == 1 && number(two, 2002) == 1 && number(two, kSide) == 0.25f && number(two, kAhead) == -1 &&
              n::status().dropped == 1,
          "ours take only empty places, and one that finds none is counted");
    step();
    check(logged.find("found no free place") != std::string::npos, "and said once");
}

void ends() {
    start();
    Body& rider = server.at(kRider);
    rider.pending = pose(10);
    set(kRider, pose(10), {{kSide, 0.25f}, {kAhead, -0.5f}});
    step(2);
    rider.play({});  // the pose ended, by whatever
    step();
    check(only_the_game(rider), "the places are free in the step in which the pose ends");
    step(2);
    check(n::status().held == 0, "and the player is forgotten");
    // the same player with other components (on a horse, off it), then a step in which nothing can be read
    rider.pending = pose(20);
    set(kRider, pose(20), {{kSide, 0.25f}});
    step();
    ++rider.layout;
    step(2);
    check(number(rider, kSide) == 0.25f, "the numbers stay when the same player's components change");
    unreadable = true;
    step(2);
    unreadable = false;
    check(number(rider, kSide) == 0.25f, "and when a step cannot be read");
    // one pose after the other, each with its own numbers
    rider.pending = pose(40);
    set(kRider, pose(40), {{kSide, 0.1f}});
    step();
    rider.pending = pose(41);
    check(set(kRider, pose(41), {{kSide, 0.9f}}) == KILN_OK && set(kRider, pose(40), {{kSide, 0.2f}}) == KILN_OK, "the pose that plays and the next one hold their own");
    step();
    check(number(rider, kSide) == 0.9f, "the next one's come with it");
    check(set(kRider, pose(40), {{kSide, 0.5f}}) == KILN_ECS_ERR_CONFLICT, "a pose that is over takes no numbers");
    // somebody else under the same id
    const auto before = target(kRider);
    const auto at = pose(41);
    const KilnPaNumber one{kSide, 1};
    rider.generation = 2;
    check(n::pose_numbers(&before, &at, &one, 1) == KILN_ECS_ERR_STALE, "a player who left takes none");
    step(2);
    check(n::status().held == 0, "and is not held any more");
    check(rider.requests_of(kSide) == 0, "nor is anything left in the Actor");
    rider.play(pose(50));
    set(kRider, pose(50), {{kSide, 1}});
    step();
    server.erase(kRider);
    step();
    check(n::status().held == 0, "a player who is gone is forgotten");
}

void refusals() {
    start();
    server.at(kRider).play(pose(10));
    check(set(kRider, pose(10), {{999, 1}}) == KILN_ERR_INVALID_ARGUMENT, "a number no pose reads is refused");
    check(set(kRider, pose(10), {{kSide, NAN}}) == KILN_ERR_INVALID_ARGUMENT, "so is one that is no number");
    check(set(kRider, pose(10), {{kSide, 1}, {kSide, 2}}) == KILN_ERR_INVALID_ARGUMENT, "and one given twice");
    server.at(kWolf).play(buck(10));
    check(set(kWolf, buck(10), {{kSide, 1}}) == KILN_ERR_INVALID_ARGUMENT, "and a creature takes only the start of a sequence of its own");
    check(set(kRider, pose(10), {{kBuckStart, 1}}) == KILN_ERR_INVALID_ARGUMENT, "which a player does not");
}

// A creature's sequence on the server's clock, beside a player's pose with the same start.
void two_bodies() {
    start();
    Body &rider = server.at(kRider), &wolf = server.at(kWolf);
    rider.pending = pose(10);
    wolf.pending = buck(10);
    check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, 100.5f}}) == KILN_OK && set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 100.5f}}) == KILN_OK,
          "a player and a creature are given one start");
    step();
    check(number(rider, kStart) == 100.5f && number(wolf, kBuckStart) == 100.5f && wolf.input_marks == 1, "and both graphs have it in the same step");
    check(wolf.actor_marks == 0 && wolf.requests_of(kBuckStart) == 0 && number(wolf, 1001) == 1 && number(wolf, 1011) == 10 && number(wolf, kGliderTime) == 5 &&
              number(wolf, kSide) == -1 && no_space == 0,
          "the creature's Actor stays as it is, and so do the game's numbers");
    check(n::status().held == 1 && n::status().creatures == 1, "the status counts them apart");
    check(set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 90}}) == KILN_OK, "it can be moved while it plays");
    step(3);
    check(number(wolf, kBuckStart) == 90 && wolf.input_marks == 4, "and stays, step after step");
    // the next sequence, while this one's picture fades
    wolf.pending = shake(20);
    set(kWolf, shake(20), {{KILN_PA_NUMBER_START, 120}});
    step();
    check(number(wolf, kShakeStart) == 120 && number(wolf, kBuckStart) == 90, "the next sequence's start comes while the last one still fades");
    step(5);
    check(number(wolf, kBuckStart) == 90, "for half a second");
    step(2);
    check(number(wolf, kBuckStart) == -1 && number(wolf, kShakeStart) == 120, "then the last one's goes");
    // the same again while it fades
    wolf.pending = shake(30);
    set(kWolf, shake(30), {{KILN_PA_NUMBER_START, 130}});
    step();
    int places = 0;
    for (int i = 0; i < 16; ++i) places += n::load_at<uint32_t>(wolf.input.data() + kPlacesAt + i * 8) == kShakeStart;
    check(number(wolf, kShakeStart) == 130 && places == 1, "the same sequence again has one start, the new one");
    step();
    check(number(wolf, kShakeStart) == 130, "also while the one before it fades");
    wolf.play({});
    step();
    check(number(wolf, kShakeStart) == 130, "a sequence that ended keeps its start for the fade, the newest first");
    step(6);
    const int marks = wolf.input_marks;
    step(2);
    check(number(wolf, kShakeStart) == -1 && wolf.input_marks == marks && n::status().creatures == 0, "then the creature is left alone");
    // over after one step
    wolf.pending = buck(35);
    set(kWolf, buck(35), {{KILN_PA_NUMBER_START, 135}});
    step();
    wolf.play({});
    step();
    check(number(wolf, kBuckStart) == 135, "one that played a single step fades as well");
    step(8);
    // never taken up
    wolf.pending = buck(40);
    set(kWolf, buck(40), {{KILN_PA_NUMBER_START, 140}});
    wolf.pending = {};
    step();
    check(number(wolf, kBuckStart) == -1 && n::status().creatures == 0, "a sequence that never began leaves nothing");
    // no place
    more = 4;
    wolf.pending = buck(50);
    set(kWolf, buck(50), {{KILN_PA_NUMBER_START, 150}});
    step();
    check(number(wolf, kBuckStart) == -1 && number(wolf, kGliderTime) == 5 && n::status().dropped == 1, "a creature whose places are all taken goes without, and it is counted");
    more = 0;
    step();
    check(number(wolf, kBuckStart) == 150, "until there is one again");
    server.erase(kWolf);
    step();
    check(n::status().creatures == 0, "a creature that is gone is forgotten");
}

// No pose of a player's reads a number, only a creature's sequence does.
void creatures_only() {
    start();
    for (auto& p : n::parts) p.wrap = 0, p.on = false;
    wraps.clear();
    logged.clear();
    n::use({{}, {}, {}, {kBuckStart}});
    step(2);
    check(wraps.size() == 1 && wraps.begin()->second.program == "locomotion_animation" && wraps.begin()->second.stage == KILN_WRAP_AFTER &&
              wraps.begin()->second.kind == KILN_WORLD_SERVER && std::string(n::status().state) == "on" && logged.empty(),
          "for creatures alone one program is wrapped, on the server");
    Body& wolf = server.at(kWolf);
    wolf.pending = buck(10);
    set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 7}});
    step();
    check(number(wolf, kBuckStart) == 7 && server.at(kRider).input_marks == 0, "and it writes the creature's start and nothing else");
}

void without_stages() {
    // the server's stage faults while a pose plays
    start();
    server.at(kRider).pending = pose(10);
    set(kRider, pose(10), {{kSide, 0.25f}, {kAhead, -0.5f}});
    step();
    for (auto& [h, w] : wraps)
        if (w.kind == KILN_WORLD_SERVER) w.disabled = KILN_WRAP_FAULT, w.detail = "it faulted";
    step();
    check(only_the_game(server.at(kRider)) && set(kRider, pose(10), {{kSide, 1}}) == KILN_ERR_UNAVAILABLE && rows[n::kRow].first == KILN_CAP_UNAVAILABLE &&
              std::string(n::status().state) == "off",
          "a lost server stage takes its numbers back and says so");
    check(rows[n::kRow].second == "the stage after actor_animation: kiln.world stopped it (it faulted)", "with the reason: " + rows[n::kRow].second);
    // the prediction part alone is missing: the pose is right all the same
    start();
    server.at(kRider).pending = pose(10);
    set(kRider, pose(10), {{kSide, 0.25f}, {kAhead, -0.5f}});
    step();
    for (auto& [h, w] : wraps)
        if (w.kind == KILN_WORLD_PREDICTION) w.disabled = KILN_WRAP_BUDGET;
    no_space = 0;
    step();
    check(number(client.at(kRider), kSide) == 0.25f && number(client.at(kRider), kAhead) == -0.5f && no_space == 1 && number(client.at(kRider), 1013) == 12 &&
              number(server.at(kRider), kDaytime) == 6 && rows[n::kRow].first == KILN_CAP_AVAILABLE,
          "without the client's stages the pose is right on its screen, and only the time of day finds no place there");
    // another contract: nothing is wrapped
    start();
    for (auto& p : n::parts) p.wrap = 0, p.on = false;
    wraps.clear();
    programs[0].contract = 1;
    step();
    check(rows[n::kRow].second == "the stage after actor_animation: the game changed this program", "a changed program is left alone: " + rows[n::kRow].second);
    // a graph that reads all three: nothing to write over
    start({});
    server.at(kRider).pending = pose(10);
    set(kRider, pose(10), {{kSide, 0.25f}, {kAhead, -0.5f}});
    step(2);
    check(logged.find("reads 3 of the numbers") != std::string::npos && number(server.at(kRider), 1013) == 12 && number(server.at(kRider), kSpareFloats[0]) == 3,
          "when the graph reads the spare ones they keep their places");
    // no pose with numbers: nothing is wrapped at all
    start();
    for (auto& p : n::parts) p.wrap = 0, p.on = false;
    wraps.clear();
    n::use({});
    step();
    check(wraps.empty() && std::string(n::status().state) == "unused", "without a pose that reads numbers no program is wrapped");
}

}  // namespace

namespace kpa::playback {
KilnResult KILN_CALL capture(KilnEntity e, KilnPaTarget* out) {
    if (!server.contains(e)) return KILN_ERR_NOT_FOUND;
    *out = target(e);
    return KILN_OK;
}
KilnResult still(const KilnPaTarget* t) {
    KilnPaTarget now{};
    if (const auto rc = capture(t->entity, &now); rc != KILN_OK) return rc;
    return std::memcmp(&now, t, sizeof now) ? KILN_ECS_ERR_STALE : KILN_OK;
}
int64_t clock() { return no_clock ? 0 : now; }
uint32_t start_number(uint32_t sequence) {
    return sequence == pose(0).id ? kStart : sequence == buck(0).id ? kBuckStart : sequence == shake(0).id ? kShakeStart : 0;
}
bool active_sequence(const uint8_t* actor, size_t size, KilnPaSequence* out) {
    if (size != kActorSize || !actor[kPlaying]) return false;
    std::memcpy(out, actor + kSequenceAt, sizeof *out);
    return true;
}
KilnResult KILN_CALL sequence_frame(const KilnPaTarget* t, KilnPaFrame* frame) {
    if (const auto rc = still(t); rc != KILN_OK) return rc;
    if (unreadable) return KILN_ECS_ERR_UNREADABLE;
    const Body& b = server.at(t->entity);
    *frame = {b.active(), b.pending, 0, b.actor[kPlaying]};
    return KILN_OK;
}
}  // namespace kpa::playback

int main() {
    world.header.size = sizeof world;
    world.game_program_find = &program_find;
    world.game_program_contract = &program_contract;
    world.game_program_list = &program_list;
    world.game_program_wrap = &program_wrap;
    world.game_wrap_info = &wrap_info;
    world.game_slice_iterate = &slice_iterate;
    world.game_slice_slot = &slice_slot;
    world.game_slice_mark = &slice_mark;
    world.component = &component;
    caps.header.size = sizeof caps;
    caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) -> KilnResult {
        rows[std::string(name.ptr, name.len)] = {state, std::string(text.ptr, text.len)};
        return KILN_OK;
    };
    api.log = [](KilnOwner, int32_t, KilnStr s) { logged.append(s.ptr, s.len).push_back('\n'); };
    layouts();
    blended_pose();
    three_numbers();
    start_time();
    game_goes_first();
    ends();
    refusals();
    two_bodies();
    creatures_only();
    without_stages();
    std::cout << (failures ? "FAILED " + std::to_string(failures) : "all of a pose's numbers' checks passed") << "\n";
    return failures ? 1 : 0;
}
