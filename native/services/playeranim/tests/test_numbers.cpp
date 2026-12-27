// SPDX-License-Identifier: MIT
// The numbers a player's pose reads (numbers.cpp), against a small copy of the game's step: the Actor's four requests, the 16 float
// places, who fills them in which order, who reads them how, and the way they go from the server to a client's screen. No game process.
#include "../numbers.cpp"

#include <bit>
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
constexpr size_t kNetworkAt = 0x10, kNetworkSize = 0xa0, kShownAt = 0x20, kShownSize = 0xd0;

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
void types(TypeDb& db, uint32_t requests = 4, bool with_end = true, uint32_t shown = 16) {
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
    db.add(strukt("keen::ecs::NetworkAnimationGraphInput", kNetworkSize, {{"animationInputs", "Inputs", kNetworkAt - 8}}));
    db.add(array_of("OtherPlaces", "Place", shown, shown * 8));
    db.add(strukt("OtherInputs", 8 + shown * 8, {{"floatInputs", "OtherPlaces", 8}}));
    db.add(strukt("keen::ecs::ClientAnimationGraphInput", kShownSize, {{"animationInputs", shown == 16 ? "Inputs" : "OtherInputs", kShownAt - 8}}));
    db.finish();
}

// ---- the world ----

struct Body {
    Bytes actor = Bytes(kActorSize), input = Bytes(kInputSize), network = Bytes(kNetworkSize), shown = Bytes(kShownSize);
    int sent = 0;  // how often its network's input was written and marked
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
std::map<KilnEntity, Body> server, client, screen;  // the client's: the players it predicts; the screen's: everybody, as that client shows them
constexpr int64_t kStep = 100'000'000;  // a step of the clock, in nanoseconds
constexpr int64_t kBegin = 20'000 * kStep, kDay = 864'000 * kStep;
int64_t now = kBegin;
int no_space = 0;  // the game's "[animation] No space for animation graph float input"
bool predicting = true, unreadable = false, no_clock = false;

// What a slice's context points at in the game: the view of its world, a client's with the time of the picture.
constexpr size_t kViewKind = 0xa1, kViewTime = 0x78;
uint8_t view[0x100]{};
const uint8_t* context[2]{view, nullptr};
bool time_known = true;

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
std::map<std::string, int> walked;  // rows the game's iterator gave, by program
KilnResult KILN_CALL slice_iterate(KilnGameSlice* s, KilnSliceEntityFn each, void* user) {
    auto& slice = *static_cast<Slice*>(s->internal);
    uint32_t row = 0;
    uint64_t iter = 0;
    for (auto& [e, body] : *slice.bodies) {
        slice.at = e;
        ++walked[slice.program->name];
        if (each(&iter, row++, e, user)) break;
    }
    return KILN_OK;
}
const char* named(const Slice& slice, int32_t list, int32_t i) {
    return (list == KILN_GAME_LIST_WRITE ? slice.program->write : slice.program->read)[i];
}
void* KILN_CALL slice_slot(KilnGameSlice* s, const uint64_t*, int32_t list, int32_t i, uint32_t* size, uint8_t*) {
    auto& slice = *static_cast<Slice*>(s->internal);
    Body& body = slice.bodies->at(slice.at);
    const std::string_view name = named(slice, list, i);
    Bytes& bytes = name == "Actor" ? body.actor : name == "NetworkAnimationGraphInput" ? body.network : name == "ClientAnimationGraphInput" ? body.shown : body.input;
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
    s.program_ctx = reinterpret_cast<KilnProgramCtx*>(context);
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
float number_in(const uint8_t* places, uint32_t id, float none = -1) {
    for (int i = 0; i < 16; ++i, places += 8) {
        if (!n::load_at<uint32_t>(places)) break;
        if (n::load_at<uint32_t>(places) == id) return n::load_at<float>(places + 4);
    }
    return none;
}
float number(const Body& b, uint32_t id) { return number_in(b.input.data() + kPlacesAt, id); }
float sent(const Body& b, uint32_t id) { return number_in(b.network.data() + kNetworkAt, id); }
float shown(KilnEntity e, uint32_t id) { return number_in(screen.at(e).shown.data() + kShownAt, id); }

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

// The game's server_to_network_animation_graph_input: everything when anything is different, and only then is it sent.
constexpr const char *kSending = "server_to_network_animation_graph_input", *kReceiving = "network_to_client_animation_graph_input";
void send(uint32_t kind, std::map<KilnEntity, Body>& bodies) {
    stages(kind, kSending, KILN_WRAP_BEFORE, bodies);
    for (auto& [e, b] : bodies)
        if (std::memcmp(b.network.data() + kNetworkAt, b.input.data() + kPlacesAt, 128)) {
            std::memcpy(b.network.data() + kNetworkAt, b.input.data() + kPlacesAt, 128);
            ++b.sent;
        }
    stages(kind, kSending, KILN_WRAP_AFTER, bodies);
}
// A picture of the client at a time of its own: network_to_client_animation_graph_input copies everybody's inputs anew. Its own player comes from
// its prediction, everybody else from the server.
void picture(int64_t at) {
    view[kViewKind] = 2;
    std::memcpy(view + kViewTime, &at, 8);
    for (auto& [e, b] : server) {
        const Body& from = client.contains(e) ? client.at(e) : b;
        std::memcpy(screen[e].shown.data() + kShownAt, from.network.data() + kNetworkAt, 128);
    }
    stages(KILN_WORLD_CLIENT, kReceiving, KILN_WRAP_AFTER, screen);
}

// One step: Pre, what was asked for begins, the server's animation, then the client's prediction with what the server sent, and a picture.
void step(int count = 1) {
    while (count--) {
        now += kStep;
        for (auto& [h, w] : wraps)
            if (w.state == KILN_WRAP_PENDING) w.state = KILN_WRAP_ACTIVE;
        n::server_pre();
        for (auto& [e, b] : server)
            if (b.pending.id) b.play(b.pending), b.pending = {};
        animate(KILN_WORLD_SERVER, server);
        send(KILN_WORLD_SERVER, server);
        if (!predicting) continue;
        KilnTickInfo tick{};
        tick.size = sizeof tick;
        tick.clock = static_cast<uint32_t>(now / kStep);
        tick.clock_period = kStep;
        n::client_pre(&tick);
        n::prediction_pre(&tick);
        for (auto& [e, b] : client)
            if (const auto it = server.find(e); it != server.end()) b.actor = it->second.actor;
        animate(KILN_WORLD_PREDICTION, client);
        send(KILN_WORLD_PREDICTION, client);
        picture(now);
    }
}

constexpr uint32_t kSide = 501, kAhead = 502, kStart = 503, kBuckStart = 504, kShakeStart = 505;
constexpr uint32_t since(uint32_t start) { return start + 100; }  // the number the clip reads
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
    for (std::string& why : n::lost_why) why.clear();
    n::predicted.clear();
    for (auto& p : n::parts) p.wrap = 0, p.on = false, p.failed = false;
    server.clear(), client.clear(), screen.clear(), wraps.clear(), rows.clear(), logged.clear();
    programs = {{"actor_animation", 0xbf5abdf2, {"ActorInput"}, {"Actor", "ServerAnimationGraphInput"}},
                {"locomotion_animation", 0xd318945f, {"Player", "Actor"}, {"ClientLocomotion", "ServerAnimationGraphInput"}},
                {kSending, 0x1f550b9b, {"ServerAnimationGraphInput"}, {"NetworkAnimationGraphInput"}},
                {kReceiving, 0x1f5be8e4, {"NetworkAnimationGraphInput"}, {"ClientAnimationGraphInput"}}};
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
    n::use({{kSide, kAhead, kStart}, spare, {kBuckStart, kShakeStart}, {{kStart, since(kStart)}, {kBuckStart, since(kBuckStart)}, {kShakeStart, since(kShakeStart)}}});
    server[kRider], server[kOther], server[kWolf], client[kRider];
    step(2);
    no_space = 0;
}
KilnResult set(KilnEntity e, KilnPaSequence s, std::vector<std::pair<uint32_t, double>> given) {
    const auto t = target(e);
    std::vector<KilnPaNumber> numbers;
    for (const auto& [id, value] : given) numbers.push_back({id, 0, value});
    return n::pose_numbers(&t, &s, numbers.data(), static_cast<uint32_t>(numbers.size()));
}
bool only_the_game(Body& b) {
    return !b.requests_of(kSide) && !b.requests_of(kAhead) && !b.requests_of(kStart) && number(b, kSide) == -1 && number(b, kAhead) == -1 && number(b, since(kStart)) == -1;
}
// Whether a graph counts from this second of the server's clock: by the seconds since then, and with no start in its places.
bool from(float seconds, double start, int64_t at) { return std::abs(seconds - (static_cast<double>(at) * 1e-9 - start)) < 0.0011; }
bool counts(const Body& b, uint32_t start, double second) { return from(number(b, since(start)), second, now) && number(b, start) == -1; }
bool still(const Body& b, uint32_t start) { return number(b, since(start)) == -1 && number(b, start) == -1; }  // and none at all

void layouts() {
    n::Layout l;
    std::string why;
    TypeDb db;
    types(db);
    check(n::read_layout(db, &l, &why) && l.requests == kRequestsAt && l.request_size == 24 && l.request_count == 4 && l.request_end == 8 &&
              l.request_value == 16 && l.places == kPlacesAt && l.place_size == 8 && l.place_count == 16 && l.place_value == 4 && l.network_places == kNetworkAt &&
              l.network_size == kNetworkSize && l.client_places == kShownAt && l.client_size == kShownSize,
          "the requests and the places are read from the game's types, inherited members too");
    TypeDb other;
    types(other, 4, false);
    check(!n::read_layout(other, &l, &why) && why == "the requests of Actor.currentServerAction look different on this build", "a renamed member turns it off with a reason");
    TypeDb fewer;
    types(fewer, 4, true, 12);
    check(!n::read_layout(fewer, &l, &why) && why == "the float inputs of ClientAnimationGraphInput look different on this build", "so does a client's input with other places");
}

float bits(uint32_t b) { return std::bit_cast<float>(b); }

// A start on its way and the seconds since then, on a server that has been up for this long.
void clock_numbers() {
    constexpr int64_t kSecond = 1'000'000'000;
    bool right = true, plain = true, forward = true;
    double worst = 0, worst_game = 0;
    for (const int64_t up : {60 * kSecond, kDay, 6 * kDay, 30 * kDay, 90 * kDay, 400 * kDay, 4'000 * kDay}) {
        for (const int64_t ago : {int64_t{0}, int64_t{1'000'000}, 370 * int64_t{1'000'000}, 3 * kSecond + 123'456'789, 55 * kSecond}) {
            const float travels = n::travel(up - ago, up);
            const double seconds = static_cast<double>(ago) * 1e-9;
            plain &= std::isnormal(travels) && travels > 0;
            right &= std::abs(n::progress(travels, up) - seconds) < 0.00101 && n::travel(up - ago, up + 40 * kSecond) == travels;
        }
        // 240 pictures a second, a clip that began a moment ago
        const int64_t start = up - 2 * kSecond, a_picture = kSecond / 240;
        const float travels = n::travel(start, up);
        for (int i = 0; i < 240; ++i) {
            const int64_t at = up + i * a_picture;
            const double moved = static_cast<double>(n::progress(travels, at + a_picture)) - static_cast<double>(n::progress(travels, at));
            forward &= moved > 0;
            worst = std::max(worst, std::abs(moved - static_cast<double>(a_picture) * 1e-9));
            const auto game = [&](int64_t t) { return static_cast<float>(static_cast<double>(t) * 1e-9) - static_cast<float>(static_cast<double>(start) * 1e-9); };
            if (up == 90 * kDay) worst_game = std::max(worst_game, static_cast<double>(game(at + a_picture) - game(at)));
        }
    }
    check(plain, "a start travels as an ordinary float, never as one that is no number");
    check(right, "the seconds since a start are right to a millisecond on a server that has been up for a minute, 90 days or eleven years, and the start stays the same");
    check(forward && worst < 0.00001, "a clip moves evenly from picture to picture there: " + std::to_string(worst * 1e6) + " microseconds off");
    check(worst_game == 0.5, "where the game's own node would stand still and jump by " + std::to_string(worst_game) + " s after 90 days");
    const int64_t up = 90 * kDay;
    bool ahead = true;
    for (const int64_t by : {int64_t{1'000'000}, 5 * kSecond, kDay - kSecond, 3 * kDay, 5'000 * kDay, INT64_MAX - up}) ahead &= n::progress(n::travel(up + by, up), up) == 0;
    check(ahead, "before its start a clip is at its first picture");
    bool past = true;
    for (const int64_t by : {20 * kDay, 25 * kDay, 90 * kDay, 5'000 * kDay}) past &= n::progress(n::travel(up - by, up), up) > 19 * 86'400.0f;
    past &= n::progress(n::travel(INT64_MIN, up), up) > 19 * 86'400.0f;
    check(past, "and one that began long ago is long over");
    check(n::progress(n::travel(5 * kSecond, 9 * kSecond), 0) == 0 && n::progress(bits(0), up) == 0 && n::progress(NAN, up) == 0 && n::progress(-1, up) == 0,
          "without a clock, or for a number that is no start, the first picture");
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
    check(counts(rider, kStart, 7) && number(rider, kSide) == 0.25f && number(rider, kAhead) == -0.5f && number(rider, kDaytime) == 6 && no_space == 0,
          "two numbers and a start time fit beside all of the game's");
    hit = true;
    step();
    check(counts(rider, kStart, 7) && number(rider, kSide) == 0.25f && number(rider, kAhead) == -0.5f && number(rider, kDaytime) == 6 && no_space == 0, "on a hit too");
}

void start_time() {
    start();
    Body& rider = server.at(kRider);
    rider.pending = pose(10);
    check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, 100.5f}, {kSide, 0.25f}, {kAhead, -0.5f}}) == KILN_OK, "a start is given without knowing its id");
    step();
    check(counts(rider, kStart, 100.5) && counts(client.at(kRider), kStart, 100.5) && number(rider, kAhead) == -0.5f, "and arrives as the pose's own number");
    check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, 1}, {kStart, 2}}) == KILN_ERR_INVALID_ARGUMENT, "twice in two ways is still twice");
    rider.play({});
    step();
    check(counts(rider, kStart, 100.5) && counts(client.at(kRider), kStart, 100.5) && number(rider, kSide) == -1 && rider.requests_of(kSide) == 0,
          "after the pose its start stays for the fade, the others go");
    check(n::load_at<int64_t>(rider.request(0) + 8) == now + n::kFade && no_space == 0, "with an end of its own");
    const int marks = rider.actor_marks;
    step(4);
    check(counts(rider, kStart, 100.5) && rider.actor_marks == marks, "nothing is written while it fades");
    step(3);
    check(only_the_game(rider), "then it goes");
    // a hit in between
    rider.pending = pose(15);
    set(kRider, pose(15), {{KILN_PA_NUMBER_START, 150}});
    step(2);
    rider.play({88, 1, 15});
    rider.ask(0, 2001, 1, now + 100 * kStep);
    step();
    check(counts(rider, kStart, 150) && counts(client.at(kRider), kStart, 150) && number(rider, 2001) == 1, "it stays beside a number of the game's sequence too");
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
    check(counts(rider, kStart, 300), "the start fades");
    rider.pending = pose(31);
    set(kRider, pose(31), {{KILN_PA_NUMBER_START, 310}});
    step();
    check(counts(rider, kStart, 310) && rider.requests_of(kStart) == 1 && n::load_at<int64_t>(rider.request(0) + 8) == n::kNoEnd, "the same pose again takes the place over");
    rider.play({});
    step();
    rider.pending = pose(40);
    set(kRider, pose(40), {{kSide, 1}, {kAhead, 2}});
    step();
    check(counts(rider, kStart, 310) && number(rider, kSide) == 1 && number(rider, kAhead) == 2, "the start fades beside the next pose's numbers");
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
    check(number(two, since(kStart)) == 0 && two.requests_of(kStart) == 1, "with a clock that cannot be read a pose stands at its first picture");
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
    const KilnPaNumber one{kSide, 0, 1};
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
    check(set(kRider, pose(10), {{kSide, NAN}}) == KILN_ERR_INVALID_ARGUMENT && set(kRider, pose(10), {{kSide, 1e300}}) == KILN_ERR_INVALID_ARGUMENT &&
              set(kRider, pose(10), {{KILN_PA_NUMBER_START, INFINITY}}) == KILN_ERR_INVALID_ARGUMENT,
          "so is one that is no number, or no float");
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
    check(counts(rider, kStart, 100.5) && counts(wolf, kBuckStart, 100.5) && wolf.input_marks == 1, "and both graphs have it in the same step");
    check(wolf.actor_marks == 0 && wolf.requests_of(kBuckStart) == 0 && number(wolf, 1001) == 1 && number(wolf, 1011) == 10 && number(wolf, kGliderTime) == 5 &&
              number(wolf, kSide) == -1 && no_space == 0,
          "the creature's Actor stays as it is, and so do the game's numbers");
    check(n::status().held == 1 && n::status().creatures == 1, "the status counts them apart");
    check(set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 90}}) == KILN_OK, "it can be moved while it plays");
    step(3);
    check(counts(wolf, kBuckStart, 90) && wolf.input_marks == 4, "and stays, step after step");
    // the next sequence, while this one's picture fades
    wolf.pending = shake(20);
    set(kWolf, shake(20), {{KILN_PA_NUMBER_START, 120}});
    step();
    check(counts(wolf, kShakeStart, 120) && counts(wolf, kBuckStart, 90), "the next sequence's start comes while the last one still fades");
    step(5);
    check(counts(wolf, kBuckStart, 90), "for half a second");
    step(2);
    check(still(wolf, kBuckStart) && counts(wolf, kShakeStart, 120), "then the last one's goes");
    // the same again while it fades
    wolf.pending = shake(30);
    set(kWolf, shake(30), {{KILN_PA_NUMBER_START, 130}});
    step();
    int places = 0;
    for (int i = 0; i < 16; ++i) places += n::load_at<uint32_t>(wolf.input.data() + kPlacesAt + i * 8) == since(kShakeStart);
    check(counts(wolf, kShakeStart, 130) && places == 1, "the same sequence again has one start, the new one");
    step();
    check(counts(wolf, kShakeStart, 130), "also while the one before it fades");
    wolf.play({});
    step();
    check(counts(wolf, kShakeStart, 130), "a sequence that ended keeps its start for the fade, the newest first");
    step(6);
    const int marks = wolf.input_marks;
    step(2);
    check(still(wolf, kShakeStart) && wolf.input_marks == marks && n::status().creatures == 0, "then the creature is left alone");
    // over after one step
    wolf.pending = buck(35);
    set(kWolf, buck(35), {{KILN_PA_NUMBER_START, 135}});
    step();
    wolf.play({});
    step();
    check(counts(wolf, kBuckStart, 135), "one that played a single step fades as well");
    step(8);
    // never taken up
    wolf.pending = buck(40);
    set(kWolf, buck(40), {{KILN_PA_NUMBER_START, 140}});
    wolf.pending = {};
    step();
    check(still(wolf, kBuckStart) && n::status().creatures == 0, "a sequence that never began leaves nothing");
    // no place
    more = 4;
    wolf.pending = buck(50);
    set(kWolf, buck(50), {{KILN_PA_NUMBER_START, 150}});
    step();
    check(still(wolf, kBuckStart) && number(wolf, kGliderTime) == 5 && n::status().dropped == 1, "a creature whose places are all taken goes without, and it is counted");
    more = 0;
    step();
    check(counts(wolf, kBuckStart, 150), "until there is one again");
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
    n::use({{}, {}, {kBuckStart}, {{kBuckStart, since(kBuckStart)}}});
    step(2);
    std::string wrapped;
    for (const auto& [h, w] : wraps) wrapped += std::to_string(w.kind) + " " + w.program.substr(0, 10) + " " + std::to_string(w.stage) + "; ";
    check(wraps.size() == 4 && wraps.at(1).program == "locomotion_animation" && wraps.at(1).stage == KILN_WRAP_AFTER && wraps.at(2).program == kSending &&
              wraps.at(3).program == kSending && wraps.at(4).program == kReceiving &&
              std::none_of(wraps.begin(), wraps.end(), [](const auto& w) { return w.second.kind == KILN_WORLD_PREDICTION; }) &&
              std::string(n::status().state) == "on" && logged.empty(),
          "for creatures alone the prediction is left alone, and so is every program that does not carry their start: " + wrapped);
    Body& wolf = server.at(kWolf);
    wolf.pending = buck(10);
    set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 7}});
    step();
    check(counts(wolf, kBuckStart, 7) && from(shown(kWolf, since(kBuckStart)), 7, now) && server.at(kRider).input_marks == 0,
          "and it writes the creature's start and nothing else");
}

// A server full of creatures: the game's iterator is asked only for the rows that have work.
void many_creatures() {
    start();
    constexpr KilnEntity kLast = kWolf + 2'999;
    for (KilnEntity e = kWolf; e <= kLast; ++e) server[e];
    predicting = false;
    step();
    walked.clear();
    step();
    check(walked["locomotion_animation"] == 4 && walked[kSending] == 0, "with nobody on the clock the server walks its two players and none of 3,000 creatures: " +
              std::to_string(walked["locomotion_animation"]) + " and " + std::to_string(walked[kSending]) + " rows");
    constexpr KilnEntity kTenth = kWolf + 9;
    server.at(kTenth).pending = buck(10);
    set(kTenth, buck(10), {{KILN_PA_NUMBER_START, 7}});
    walked.clear();
    step();
    check(counts(server.at(kTenth), kBuckStart, 7) && sent(server.at(kTenth), kBuckStart) > 0 && sent(server.at(kTenth), since(kBuckStart)) == -1, "one of them on the clock counts and sends its start");
    // before: the players; after, and twice around the sending: up to the tenth creature behind the two players
    check(walked["locomotion_animation"] == 2 + 12 && walked[kSending] == 2 * 12, "and only the rows up to it are walked: " + std::to_string(walked["locomotion_animation"]) + " and " +
              std::to_string(walked[kSending]));
    server.at(kLast).pending = buck(20);
    set(kLast, buck(20), {{KILN_PA_NUMBER_START, 8}});
    step();
    check(counts(server.at(kLast), kBuckStart, 8) && counts(server.at(kTenth), kBuckStart, 7) && sent(server.at(kLast), since(kBuckStart)) == -1, "the last row is reached too");
}

// The actual player, prediction, creature and receiving stages. Compare their graph inputs at every step,
// including the loop seam and the held endpoint. A whole clip would instead show seconds since the start.
void clip_parts() {
    start();
    n::ids.timed[0].part = {1, 2, .5f, true};
    n::ids.timed[1].part = {1, 2, .5f, false};
    Body &rider = server.at(kRider), &wolf = server.at(kWolf);
    rider.pending = pose(10);
    wolf.pending = buck(10);
    const double begins = double(now + 2 * kStep) / 1e9;
    check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, begins}}) == KILN_OK &&
          set(kWolf, buck(10), {{KILN_PA_NUMBER_START, begins}}) == KILN_OK, "clip part: one future start");
    for (int i = -1; i <= 41; ++i) {
        step();
        const float loop = 1 + std::max(i, 0) % 20 * .05f;
        const float once = 1 + std::clamp(i, 0, 20) * .05f;
        const auto near = [](float a, float b) { return std::abs(a - b) < .00001f; };
        check(near(number(rider, since(kStart)), loop) && near(number(client.at(kRider), since(kStart)), loop) &&
              near(shown(kRider, since(kStart)), loop), "clip part: loop on the server, in prediction and on the screen");
        check(near(number(wolf, since(kBuckStart)), once) && near(shown(kWolf, since(kBuckStart)), once),
              "clip part: held on the server and the screen");
        if (i == -1 || i % 5 == 0 || i == 19 || i == 21)
            std::printf("part step %d loop server/screen %.3f/%.3f once server/screen %.3f/%.3f\n", i,
                        number(rider, since(kStart)), shown(kRider, since(kStart)),
                        number(wolf, since(kBuckStart)), shown(kWolf, since(kBuckStart)));
    }
    check(sent(rider, kStart) == sent(wolf, kBuckStart) && sent(rider, since(kStart)) == -1,
          "clip part: only the usual start travelled");
    n::ids.timed[0].part = {2, 1, 2, false};
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, double(now - kStep) / 1e9}});
    step();
    check(std::abs(shown(kRider, since(kStart)) - 1.6f) < 1e-5f, "clip part: already 200 ms into a reverse clip at double speed");
    step(4);
    check(shown(kRider, since(kStart)) == 1.f && number(rider, since(kStart)) == 1.f, "clip part: held at the lower end");
}

// At exactly a repeating clip's length the game shows the first picture, and a creature's state may repeat where its part
// holds. A part that ends or begins with the clip stays a hair before that, on every way to it.
void clip_part_at_the_clips_end() {
    for (const float length : {3.f, 1.2f, 0.7666667f, 119.9f}) {
        const auto end = [&](float second) { return second < length && second > length * .99999f; };
        kpa::ClipPart open{.5f}, past{.5f, length + 1}, back{length, .5f, 1, true}, beyond{length + 1};
        check(!open.bound(length) && open.to == length, "clip end: a part without a last second ends with the clip and says its length");
        check(past.bound(length) && past.to == length && !back.bound(length) && back.from == length, "clip end: seconds past it are the end");
        beyond.bound(length);
        check(end(open.second(length)) && end(open.second(1e6)) && end(past.second(1e6)), "clip end: held before it, not on it");
        check(end(back.second(0)) && end(back.second(double(length) - .5f)), "clip end: a repeating part that begins there");
        check(end(beyond.second(0)) && end(beyond.second(5)), "clip end: a part that is only the end");
        check(end(n::progress(bits(0), 5'000'000'000, back)), "clip end: and before its start is known");
        kpa::ClipPart middle{.1f, .5f};
        middle.bound(length);
        check(middle.second(1e6) == .5f, "clip end: another end is given as it is");
    }
}

// A sequence for a villager that plays a player's timed pose: both have the state's one clock. The part that the sequence asks for
// was lost beside a pose without one, and the villager played the whole clip.
void one_clock_for_a_pose_and_a_sequence() {
    const kpa::ClipPart whole{}, part{.1f, .5f, .5f, false, 1.3f}, other{.2f, .5f, .5f, false, 1.3f};
    n::Ids ids;
    ids.timed = {{7, 70, whole}, {3, 30, other}, {5, 50, part}, {9, 90, whole}, {7, 70, part}, {3, 30, part}, {5, 50, whole}, {9, 90, whole}, {5, 50, part}};
    const auto differ = ids.one_clock_each();
    const std::vector<n::Timed> want = {{3, 30, other}, {5, 50, part}, {7, 70, part}, {9, 90, whole}};
    check(ids.timed == want, "one clock: a pose without a part takes the sequence's, one with a part keeps it");
    check(differ == std::vector<uint32_t>{3}, "one clock: only two different parts are told");
}

// AnimationStart.Ago(4.13 s) on a pose that plays the whole of a long clip, let go after 0.60 s: a piece of the clip without a
// state of its own.
void a_piece_without_a_state() {
    for (const bool own : {true, false}) {  // the player's own screen with its prediction, and somebody else's
        start();
        step(3);
        if (!own) client.erase(kRider);
        Body& rider = server.at(kRider);
        const int64_t asked = now;
        const auto at = [&](float second, double from = 4.13) { return std::abs(second - (from + double(now - asked) / 1e9)) < 0.002; };
        const auto everywhere = [&] {
            return at(number(rider, since(kStart))) && (!own || at(number(client.at(kRider), since(kStart)))) && at(shown(kRider, since(kStart)));
        };
        rider.pending = pose(10);
        check(set(kRider, pose(10), {{KILN_PA_NUMBER_START, double(asked) / 1e9 - 4.13}}) == KILN_OK, "piece: a start that is over");
        bool right = true;
        for (int i = 0; i < 6; ++i) {
            step();
            right &= everywhere();
            if (!i || i == 5) std::printf("piece %s: %.2f s after the call the clip is at server %.3f, screen %.3f\n", own ? "own" : "other",
                                          double(now - asked) / 1e9, number(rider, since(kStart)), shown(kRider, since(kStart)));
        }
        check(right, "piece: 4.13 s into the clip and on from there, on the server, in the prediction and on the screen");
        rider.play({});
        step(4);
        check(everywhere(), "piece: while the pose fades the clip goes on past the end of the piece");
        step(3);
        check(number(rider, since(kStart)) == -1 && rider.requests_of(kStart) == 0, "piece: then nothing of it is left");
        // One state has one clock: another piece within the fade of the last takes the fading picture along.
        rider.pending = pose(20);
        set(kRider, pose(20), {{KILN_PA_NUMBER_START, double(asked) / 1e9 - 4.13}});
        step(2);
        rider.play({});
        step();
        rider.pending = pose(30);
        set(kRider, pose(30), {{KILN_PA_NUMBER_START, double(asked) / 1e9 - 9}});
        step();
        check(at(number(rider, since(kStart)), 9) && at(shown(kRider, since(kStart)), 9), "piece: the next one of the same state has the clock at once");
    }
}

// What goes over the network, and what a client's screen shows, on a server that has been up for 90 days.
void ninety_days() {
    start();
    now = kBegin + 90 * kDay;
    step(3);
    Body &rider = server.at(kRider), &wolf = server.at(kWolf);
    const double begins = static_cast<double>(now + kStep) * 1e-9;
    rider.pending = pose(10), wolf.pending = buck(10);
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, begins}, {kSide, 0.25f}});
    set(kWolf, buck(10), {{KILN_PA_NUMBER_START, begins}});
    const int before = rider.sent, wolf_before = wolf.sent, own_before = client.at(kRider).sent;
    step();
    check(rider.sent == before + 1 && wolf.sent == wolf_before + 1 && client.at(kRider).sent == own_before + 1, "a pose and a creature's sequence are sent when they begin");
    const float travels = sent(rider, kStart);
    check(travels > 0 && sent(wolf, kBuckStart) == travels && sent(client.at(kRider), kStart) == travels && sent(rider, since(kStart)) == -1 && sent(wolf, since(kBuckStart)) == -1,
          "with one start for both, and no seconds");
    step(20);
    check(rider.sent == before + 1 && wolf.sent == wolf_before + 1 && client.at(kRider).sent == own_before + 1, "and not again while nothing changes, although the server's own graphs count");
    check(counts(rider, kStart, begins) && counts(wolf, kBuckStart, begins) && counts(client.at(kRider), kStart, begins), "they count from it to the millisecond");
    bool one = true, even = true;
    float last = -1;
    for (int i = 0; i < 48; ++i) {  // 240 pictures a second between two steps, and beyond the next
        const int64_t at = now + i * (kStep / 24);
        picture(at);
        const float rider_at = shown(kRider, since(kStart)), wolf_at = shown(kWolf, since(kBuckStart));
        one &= rider_at == wolf_at && from(rider_at, begins, at) && shown(kRider, kStart) == -1 && shown(kWolf, kBuckStart) == -1;
        even &= last < 0 || std::abs(rider_at - last - static_cast<float>(kStep / 24) * 1e-9f) < 1e-5f;
        last = rider_at;
    }
    check(one, "on a screen the player and the creature are at one moment of their clips, in every picture");
    check(even, "and move evenly between two steps of the clock");
    check(shown(kRider, kSide) == 0.25f && shown(kRider, kDaytime) == 6 && shown(kWolf, 1001) == 1 && shown(kOther, kDaytime) == 6, "every other number is shown as it is");
    // the client without its own prediction of the player: another player's screen
    client.erase(kRider);
    picture(now);
    check(from(shown(kRider, since(kStart)), begins, now), "another player's screen shows the same");
    // what changes is sent, once
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, begins}, {kSide, 0.5f}});
    step(5);
    check(rider.sent == before + 2 && sent(rider, kSide) == 0.5f && sent(rider, kStart) == travels, "another number of the pose is sent once, with the start as it was");
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, begins + 1.5}, {kSide, 0.5f}});
    step(5);
    check(rider.sent == before + 3 && sent(rider, kStart) != travels && from(shown(kRider, since(kStart)), begins + 1.5, now), "and so is another start");
    rider.play({});
    step(20);
    const int after = rider.sent;
    check(sent(rider, kStart) == -1 && sent(rider, since(kStart)) == -1 && shown(kRider, since(kStart)) == -1, "when the pose is over and faded, nothing is left of it");
    step(10);
    check(rider.sent == after && no_space == 0, "and nothing more is sent");
    // the clock of a client that does not know where the time of its pictures is
    n::view_time = 0;
    picture(now + kStep / 3);
    check(from(shown(kWolf, since(kBuckStart)), begins, now), "without the time of the picture a clip moves with the client's clock");
    n::view_time = kViewTime;
    picture(now + 100 * kStep + 1);
    check(from(shown(kWolf, since(kBuckStart)), begins, now), "nor is a time taken that is seconds away from it");
    now = kBegin;
}

// The other stages of Kiln's that write or slow down what the same player's graph reads: one screen's own numbers (kiln.creatures, the last Before of
// client_update_animation_graph_2) and action speed (kiln.combat, around the same program). Both come after the client's input is copied and the
// start is seconds, so they meet a number like any other.
void beside_the_others() {
    start();
    Body& rider = server.at(kRider);
    hit = true;
    rider.pending = pose(10);
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, 1'999}, {kSide, 0.25f}, {kAhead, -0.5f}});
    step(3);
    uint8_t* places = screen.at(kRider).shown.data() + kShownAt;
    const auto screens_own = [&](uint32_t id, float value) {  // anim_screen.cpp's way: over the place with the id, else into the first empty one
        for (int i = 0; i < 16; ++i) {
            const auto there = n::load_at<uint32_t>(places + i * 8);
            if (there && there != id) continue;
            n::store_at(places + i * 8, id), n::store_at(places + i * 8 + 4, value);
            return true;
        }
        return false;
    };
    const int64_t at = now + kStep / 7;
    bool right = true;
    for (int i = 0; i < 3; ++i) {
        picture(at + i);
        right &= screens_own(kSide, 0.75f) && shown(kRider, kSide) == 0.75f;  // this screen shows another number of the pose
        right &= from(shown(kRider, since(kStart)), 1'999, at) && shown(kRider, kAhead) == -0.5f && shown(kRider, kDaytime) == 6 && shown(kRider, 1013) == 12;
    }
    check(right && no_space == 0, "a player with a pose of two numbers and a start, a hit, and one screen's own number: each is there in every picture");
    check(sent(rider, kSide) == 0.25f && sent(rider, since(kStart)) == -1, "and none of it goes back to the server's numbers");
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
    // what keeps the seconds from the network is missing: they are sent, step by step, and the picture is right
    start();
    server.at(kRider).pending = pose(10), server.at(kWolf).pending = buck(10);
    set(kRider, pose(10), {{KILN_PA_NUMBER_START, 1'990}});
    set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 1'990}});
    for (auto& [h, w] : wraps)
        if (w.program == kSending) w.disabled = KILN_WRAP_FAULT;
    step(3);
    const int sent_before = server.at(kWolf).sent;
    step(3);
    check(server.at(kWolf).sent == sent_before + 3 && from(shown(kWolf, since(kBuckStart)), 1'990, now) && from(shown(kRider, since(kStart)), 1'990, now) &&
              rows[n::kRow].first == KILN_CAP_AVAILABLE && logged.find("are sent in every step") != std::string::npos && std::string(n::status().state) == "on",
          "without the stages around the sending the seconds are sent in every step, and shown");
    // a client without its own stage: the start stays a start there, and no clip is thrown to its end by it
    start();
    server.at(kWolf).pending = buck(10);
    set(kWolf, buck(10), {{KILN_PA_NUMBER_START, 1'990}});
    step();
    for (auto& [h, w] : wraps)
        if (w.program == kReceiving) w.disabled = KILN_WRAP_FAULT, w.detail = "it faulted";
    step();
    check(shown(kWolf, since(kBuckStart)) == -1 && shown(kWolf, kBuckStart) > 0 && rows[n::kRow].first == KILN_CAP_AVAILABLE &&
              rows[n::kRow].second.find("stands still on this client: the stage after network_to_client_animation_graph_input") != std::string::npos,
          "without the client's stage a clip reads no number and stands at its first picture, and the row says so");
    // what boot can tell
    std::string why;
    check(n::can_count(&why), "with program wraps a side can place clips by the clock");
    const auto wrap = world.game_program_wrap;
    world.game_program_wrap = nullptr;
    check(!n::can_count(&why) && why == "kiln.world has no program wraps here", "without them it cannot, and boot knows");
    world.game_program_wrap = wrap;
    static std::string off_row;
    static bool dedicated = false;
    caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
        out->state = std::string_view(name.ptr, name.len) == off_row ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE;
        out->text = n::str("not on this build");
        return KILN_OK;
    };
    const auto side = api.side;
    api.side = []() -> uint32_t { return dedicated ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT; };
    check(n::can_count(&why), "with both rows of kiln.world on it can");
    off_row = "systems.wraps.client";
    check(!n::can_count(&why) && why == "systems.wraps.client is off: not on this build", "a client whose own world takes no wraps cannot, and boot knows that too: " + why);
    dedicated = true;
    check(n::can_count(&why), "a dedicated server has no client's world and does not ask for it");
    off_row = "systems.wraps";
    check(!n::can_count(&why), "but for its own");
    dedicated = false;
    api.side = side, caps.find = nullptr;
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
    // a build on which the time of the picture is somewhere else
    time_known = false;
    start();
    check(!n::view_time && logged.find("moves 60 times a second") != std::string::npos, "a build without the time of the picture says that clips move with the clock");
    time_known = true;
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
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.feature = [](KilnStr name) -> bool { return time_known && std::string_view(name.ptr, name.len) == "playeranim.draw_time"; };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view of(name.ptr, name.len);
        if (of != "playeranim/view.kind" && of != "playeranim/view.time") return KILN_ERR_NOT_FOUND;
        *out = of == "playeranim/view.kind" ? kViewKind : kViewTime;
        return KILN_OK;
    };
    layouts();
    clock_numbers();
    blended_pose();
    three_numbers();
    start_time();
    game_goes_first();
    ends();
    refusals();
    two_bodies();
    creatures_only();
    many_creatures();
    clip_parts();
    clip_part_at_the_clips_end();
    one_clock_for_a_pose_and_a_sequence();
    a_piece_without_a_state();
    ninety_days();
    beside_the_others();
    without_stages();
    std::cout << (failures ? "FAILED " + std::to_string(failures) : "all of a pose's numbers' checks passed") << "\n";
    return failures ? 1 : 0;
}
