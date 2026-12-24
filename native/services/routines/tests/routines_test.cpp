// SPDX-License-Identifier: MIT
// kiln.routines on the host (no game, no Wine).
//  - plan: the wire document of format 1 (the golden text and hash are the constants Kiln.Blocks.Tests asserts
//    Kiln.Blocks writes and Kiln.TestKit.Tests feeds the kit's model), what is refused, which window a minute takes;
//  - hooks: the engine against a stubbed villager worker. The stub game keeps the facts the hooks rely on: SetState
//    runs the old state's exit and the new one's enter at once (through the state's handler, DecideTask included),
//    leaves previousState alone when it leaves FinishTask, and SetDecision clears the failure count;
//  - state: the change queue, one completion per change, the events.
//   native/services/routines/tests/run.sh
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <map>
#include <string>
#include <thread>
#include <vector>

#include "../engine.h"
#include "../plan.h"
#include "../state.h"

using namespace kroutines;

namespace {

int g_fail = 0, g_pass = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        if (cond) ++g_pass;                                             \
        else {                                                          \
            ++g_fail;                                                   \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
        }                                                               \
    } while (0)
#define CHECK_EQ(a, b)                                                                                      \
    do {                                                                                                    \
        if ((a) == (b)) ++g_pass;                                                                           \
        else {                                                                                              \
            ++g_fail;                                                                                       \
            std::printf("FAIL %s:%d: %s == %s (%lld vs %lld)\n", __FILE__, __LINE__, #a, #b, static_cast<long long>(a), \
                        static_cast<long long>(b));                                                         \
        }                                                                                                   \
    } while (0)
#define CHECK_STR(a, b)                                                                                               \
    do {                                                                                                              \
        const std::string got_ = (a), want_ = (b);                                                                    \
        if (got_ == want_) ++g_pass;                                                                                  \
        else {                                                                                                        \
            ++g_fail;                                                                                                 \
            std::printf("FAIL %s:%d: %s == \"%s\" (got \"%s\")\n", __FILE__, __LINE__, #a, want_.c_str(), got_.c_str()); \
        }                                                                                                             \
    } while (0)

const char kGoldenHash[] = "02dcb72ca219f3a72202cede3638112dda4aa5a71948b89543c43f667c4d3ebb";
const char kGoldenWire[] =
    R"({"format":1,"key":"routine-test:day","planVersion":2,"contentHash":"02dcb72ca219f3a72202cede3638112dda4aa5a71948b89543c43f667c4d3ebb","windows":[{"startMinute":360,"endMinute":720,"allDay":false,"priority":0,"task":{"kind":"inspect"}},{"startMinute":1320,"endMinute":360,"allDay":false,"priority":5,"task":{"kind":"sleep"}},{"startMinute":0,"endMinute":0,"allDay":true,"priority":-1,"task":{"kind":"sit"}}],"fallback":{"kind":"roam"}})";

std::string replaced(std::string s, const std::string& what, const std::string& with) {
    const size_t at = s.find(what);
    if (at == std::string::npos) {
        std::printf("FAIL replaced(): \"%s\" is not in the text\n", what.c_str());
        ++g_fail;
        return s;
    }
    return s.replace(at, what.size(), with);
}

// A window's task as the wire writes it (since 1.0: a travel task with its members, in another order than the canonical).
std::string task_json(const Window& w) {
    if (w.task == Kind::GoTo)
        return "{\"kind\":\"goTo\",\"radiusMm\":" + std::to_string(w.radius_mm) + ",\"heightMm\":" + std::to_string(w.height_mm) +
               ",\"place\":\"" + w.place + "\"}";
    if (w.task == Kind::Job)
        return "{\"station\":\"" + w.place + "\",\"kind\":\"job\",\"radiusMm\":" + std::to_string(w.radius_mm) + ",\"heightMm\":" +
               std::to_string(w.height_mm) + ",\"workMinutes\":" + std::to_string(w.work_minutes) + "}";
    return "{\"kind\":\"" + std::string(kind_name(w.task)) + "\"}";
}

// A wire document for a plan the test writes itself.
std::string wire(const std::string& key, Kind fallback, std::vector<Window> windows = {}, uint32_t version = 1) {
    std::string s = "{\"format\":1,\"key\":\"" + key + "\",\"planVersion\":" + std::to_string(version) + ",\"contentHash\":\"" +
                    sha256_hex(canonical(version, windows, fallback)) + "\",\"windows\":[";
    for (size_t i = 0; i < windows.size(); ++i) {
        const Window& w = windows[i];
        if (i) s += ',';
        s += "{\"startMinute\":" + std::to_string(w.start) + ",\"endMinute\":" + std::to_string(w.end) + ",\"allDay\":" +
             (w.all_day ? "true" : "false") + ",\"priority\":" + std::to_string(w.priority) + ",\"task\":" + task_json(w) + "}";
    }
    return s + "],\"fallback\":{\"kind\":\"" + kind_name(fallback) + "\"}}";
}

Window all_day(Kind k) { return Window{0, 0, true, 0, k}; }
// since 1.0: a goTo or job window (all day unless a start and end are given)
Window go_to(const char* place, int32_t radius_mm = 3000, int32_t height_mm = 1500, int32_t start = 0, int32_t end = 0) {
    Window w{start, end, start == end, 0, Kind::GoTo};
    w.place = place;
    w.radius_mm = radius_mm;
    w.height_mm = height_mm;
    return w;
}
Window job_at(const char* station, int32_t minutes = 30, int32_t radius_mm = 2000, int32_t height_mm = 1000, int32_t start = 0, int32_t end = 0) {
    Window w{start, end, start == end, 0, Kind::Job};
    w.place = station;
    w.radius_mm = radius_mm;
    w.height_mm = height_mm;
    w.work_minutes = minutes;
    return w;
}

std::shared_ptr<const Plan> plan_of(const std::string& text) {
    auto p = std::make_shared<Plan>();
    std::string problem;
    if (!parse_plan(text, *p, problem)) {
        std::printf("FAIL plan_of: %s\n", problem.c_str());
        ++g_fail;
    }
    return p;
}

// ---------------------------------------------------------------------------------------------------- plan ----

void test_sha256() {
    CHECK(sha256_hex("") == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    CHECK(sha256_hex("abc") == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    CHECK(sha256_hex("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq") == "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1");
    CHECK(sha256_hex(std::string(1000000, 'a')) == "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0");
    // every tail length around the block and padding edges gives 64 hex digits and differs from its neighbour
    std::string last;
    for (size_t n = 54; n <= 66; ++n) {
        const std::string h = sha256_hex(std::string(n, 'x'));
        CHECK(h.size() == 64 && h != last);
        last = h;
    }
}

void test_plan_golden() {
    Plan p;
    std::string problem;
    CHECK(parse_plan(kGoldenWire, p, problem));
    CHECK(problem.empty());
    CHECK(p.key == "routine-test:day" && p.mod == "routine-test" && p.version == 2 && p.hash == kGoldenHash);
    CHECK_EQ(p.windows.size(), 3u);
    CHECK(p.windows[1].start == 1320 && p.windows[1].end == 360 && !p.windows[1].all_day && p.windows[1].priority == 5 &&
          p.windows[1].task == Kind::Sleep);
    CHECK(p.windows[2].all_day && p.windows[2].priority == -1 && p.windows[2].task == Kind::Sit);
    CHECK(p.fallback == Kind::Roam);
    // any property order, and whitespace between tokens
    const char shuffled[] =
        R"( { "fallback" : {"kind":"roam"}, "windows":[ {"task":{"kind":"inspect"},"priority":0,"allDay":false,"endMinute":720,"startMinute":360},{"startMinute":1320,"endMinute":360,"allDay":false,"priority":5,"task":{"kind":"sleep"}},{"startMinute":0,"endMinute":0,"allDay":true,"priority":-1,"task":{"kind":"sit"}}],"contentHash":"02dcb72ca219f3a72202cede3638112dda4aa5a71948b89543c43f667c4d3ebb","planVersion":2,"key":"routine-test:day","format":1 } )";
    Plan q;
    CHECK(parse_plan(shuffled, q, problem));
    CHECK(q.hash == kGoldenHash && q.windows.size() == 3);
    // a plan with no window at all
    Plan e;
    CHECK(parse_plan(wire("m:empty", Kind::Vanilla), e, problem));
    CHECK(e.windows.empty() && e.select(100) == -1 && e.task_at(-1) == Kind::Vanilla);
}

void refused(const std::string& text, const char* says) {
    Plan p;
    p.key = "untouched";
    std::string problem;
    const bool ok = parse_plan(text, p, problem);
    if (ok || problem.find(says) == std::string::npos) {
        ++g_fail;
        std::printf("FAIL refused(\"%s\"): %s\n", says, ok ? "accepted" : problem.c_str());
    } else ++g_pass;
    CHECK(p.key == "untouched");  // a refused document leaves the output alone
}

void test_plan_refusals() {
    const std::string g = kGoldenWire;
    refused(replaced(g, "\"priority\":5", "\"priority\":6"), "contentHash");
    refused(replaced(g, "\"format\":1", "\"format\":2"), "format 2");
    refused(replaced(g, "\"format\":1,", "\"format\":1,\"owner\":\"x\","), "owner");
    refused(replaced(g, "\"format\":1,", "\"format\":1,\"format\":1,"), "twice");
    refused(replaced(g, "\"format\":1,", ""), "all needed");
    refused(replaced(g, "{\"kind\":\"inspect\"}", "{\"kind\":\"inspect\",\"duration\":5}"), "nothing else");
    refused(replaced(g, "{\"kind\":\"inspect\"}", "{\"duration\":5}"), "not part of a task");
    refused(replaced(g, "{\"kind\":\"inspect\"}", "{\"kind\":\"goTo\"}"), "a goTo takes kind, place, radiusMm and heightMm");
    refused(replaced(g, "{\"kind\":\"inspect\"}", "{\"kind\":\"job\"}"), "a job takes kind, station, radiusMm, heightMm and workMinutes");
    refused(replaced(g, "{\"kind\":\"inspect\"}", "{\"kind\":\"patrol\"}"), "not a task of this version");
    refused(replaced(g, "\"priority\":0,", ""), "all needed");
    refused(replaced(g, "\"priority\":0,", "\"priority\":0,\"priority\":0,"), "twice");
    refused(replaced(g, "\"priority\":0,", "\"priority\":0,\"radius\":3,"), "not part of a window");
    refused(replaced(g, "\"startMinute\":360", "\"startMinute\":360.5"), "whole number");
    refused(replaced(g, "\"startMinute\":360", "\"startMinute\":3e2"), "whole number");
    refused(replaced(g, "\"startMinute\":360", "\"startMinute\":0360"), "leading zero");
    refused(replaced(g, "\"startMinute\":360", "\"startMinute\":\"360\""), "whole number");
    refused(replaced(g, "\"allDay\":false", "\"allDay\":0"), "true or false");
    refused(replaced(g, "routine-test:day", "day"), "<mod>:<name>");
    refused(replaced(g, "routine-test:day", ":day"), "<mod>:<name>");
    refused(replaced(g, "routine-test:day", "routine-test:"), "<mod>:<name>");
    refused(replaced(g, "routine-test:day", "routine test:day"), "<mod>:<name>");
    refused(replaced(g, "routine-test:day", "a:b:c"), "<mod>:<name>");
    refused(replaced(g, "\"planVersion\":2", "\"planVersion\":-1"), "32 bits");
    refused(replaced(g, "\"planVersion\":2", "\"planVersion\":4294967296"), "32 bits");
    refused(g + "x", "text after");
    refused("[" + g + "]", "expected");
    refused("{", "string expected");
    refused("", "expected");
    refused(std::string(KILN_ROUTINES_MAX_PLAN_BYTES + 1, ' '), "16384 bytes");
    // the numbers' rules, with a hash that fits the content: the rule refuses, not the hash
    refused(wire("m:p", Kind::Vanilla, {}, 0), "planVersion is 0");
    refused(wire("m:p", Kind::Sleep), "vanilla, idle or roam");
    refused(wire("m:p", Kind::Sit), "vanilla, idle or roam");
    refused(wire("m:p", Kind::Inspect), "vanilla, idle or roam");
    refused(wire("m:p", Kind::Idle, {Window{-1, 10, false, 0, Kind::Idle}}), "startMinute is outside");
    refused(wire("m:p", Kind::Idle, {Window{0, 1440, false, 0, Kind::Idle}}), "endMinute is outside");
    refused(wire("m:p", Kind::Idle, {Window{600, 600, false, 0, Kind::Idle}}), "same minute");
    refused(wire("m:p", Kind::Idle, {Window{0, 60, true, 0, Kind::Idle}}), "whole day");
    std::vector<Window> many;
    for (int i = 0; i < 65; ++i) many.push_back(Window{i, i + 1, false, 0, Kind::Idle});
    refused(wire("m:p", Kind::Idle, many), "more than 64 windows");
    many.pop_back();
    Plan p;
    std::string problem;
    CHECK(parse_plan(wire("m:p", Kind::Idle, many), p, problem));
    CHECK_EQ(p.windows.size(), 64u);
    CHECK(parse_plan(wire("m:p", Kind::Roam, {Window{1439, 0, false, INT32_MIN, Kind::Idle}}, UINT32_MAX), p, problem));
}

// Since 1.0 (routines.anchors, routines.jobs): a goTo window names a place by its local name, with the arrival's
// horizontal radius and height tolerance in whole millimetres; a job window names its station and its work minutes.
const char kTravelCanonical[] =
    R"({"fallback":{"kind":"idle"},"format":1,"planVersion":1,"windows":[{"allDay":false,"endMinute":720,"priority":0,"startMinute":360,"task":{"heightMm":1500,"kind":"goTo","place":"market","radiusMm":3000}},{"allDay":false,"endMinute":1080,"priority":0,"startMinute":720,"task":{"heightMm":1000,"kind":"job","radiusMm":2000,"station":"mill","workMinutes":90}}]})";

std::string travel_wire(const std::string& go_task, const std::string& job_task, const std::string& hash) {
    return R"({"format":1,"key":"m:travel","planVersion":1,"contentHash":")" + hash +
           R"(","windows":[{"startMinute":360,"endMinute":720,"allDay":false,"priority":0,"task":)" + go_task +
           R"(},{"startMinute":720,"endMinute":1080,"allDay":false,"priority":0,"task":)" + job_task + R"(}],"fallback":{"kind":"idle"}})";
}

void test_plan_travel() {
    const std::string hash = sha256_hex(kTravelCanonical);
    const std::string go = R"({"kind":"goTo","place":"market","radiusMm":3000,"heightMm":1500})";
    const std::string job = R"({"workMinutes":90,"station":"mill","kind":"job","heightMm":1000,"radiusMm":2000})";
    Plan p;
    std::string problem;
    CHECK(parse_plan(travel_wire(go, job, hash), p, problem));
    if (!problem.empty()) std::printf("  travel plan: %s\n", problem.c_str());
    CHECK_EQ(p.windows.size(), 2u);
    CHECK(p.windows[0].task == Kind::GoTo && p.windows[0].place == "market" && p.windows[0].radius_mm == 3000 && p.windows[0].height_mm == 1500);
    CHECK(p.windows[1].task == Kind::Job && p.windows[1].place == "mill" && p.windows[1].radius_mm == 2000 && p.windows[1].height_mm == 1000 &&
          p.windows[1].work_minutes == 90);
    CHECK(canonical(p.version, p.windows, p.fallback) == kTravelCanonical);
    CHECK(travels(Kind::GoTo) && travels(Kind::Job) && !travels(Kind::Roam) && !travels(Kind::Idle));
    CHECK(std::string(kind_name(Kind::GoTo)) == "goTo" && std::string(kind_name(Kind::Job)) == "job");
    // the older kinds' documents and hashes are unchanged (the golden plan above), and a travel window's members are its
    // hash's: another radius is another plan
    refused(travel_wire(replaced(go, "3000", "3001"), job, hash), "contentHash");
    refused(travel_wire(replaced(go, "\"market\"", "\"square\""), job, hash), "contentHash");
    refused(travel_wire(go, replaced(job, "90", "91"), hash), "contentHash");
    // every member once, each of its own kind's, in range; a local name
    refused(travel_wire(replaced(go, ",\"heightMm\":1500", ""), job, hash), "a goTo takes kind, place, radiusMm and heightMm");
    refused(travel_wire(replaced(go, "\"place\"", "\"station\""), job, hash), "a goTo takes kind, place, radiusMm and heightMm");
    refused(travel_wire(go, replaced(job, "\"workMinutes\":90,", ""), hash), "a job takes kind, station, radiusMm, heightMm and workMinutes");
    refused(travel_wire(go, replaced(job, "\"station\"", "\"place\""), hash), "a job takes kind, station");
    refused(travel_wire(replaced(go, "\"radiusMm\":3000", "\"radiusMm\":3000,\"radiusMm\":3000"), job, hash), "twice");
    refused(travel_wire(replaced(go, "\"radiusMm\":3000", "\"radiusMm\":0"), job, hash), "radiusMm");
    refused(travel_wire(replaced(go, "\"heightMm\":1500", "\"heightMm\":-5"), job, hash), "heightMm");
    refused(travel_wire(replaced(go, "\"radiusMm\":3000", "\"radiusMm\":2147483648"), job, hash), "radiusMm");
    refused(travel_wire(replaced(go, "\"radiusMm\":3000", "\"radiusMm\":3.5"), job, hash), "whole number");
    refused(travel_wire(go, replaced(job, "\"workMinutes\":90", "\"workMinutes\":-1"), hash), "workMinutes");
    refused(travel_wire(replaced(go, "\"market\"", "\"mar ket\""), job, hash), "local name");
    refused(travel_wire(replaced(go, "\"market\"", "\"\""), job, hash), "local name");
    refused(travel_wire(replaced(go, "\"market\"", "\"m:market\""), job, hash), "local name");
    refused(travel_wire(replaced(go, "\"market\"", "3"), job, hash), "string");
    refused(travel_wire(replaced(go, "\"kind\":\"goTo\",", "\"kind\":\"goTo\",\"speed\":2,"), job, hash), "not part of a task");
    // never the fallback (a fallback has nowhere to go)
    refused(R"({"format":1,"key":"m:p","planVersion":1,"contentHash":"00","windows":[],"fallback":{"kind":"goTo","place":"a","radiusMm":1,"heightMm":1}})",
            "vanilla, idle or roam");
    // round trip through the test's own writer (members in another order) and the extremes of the ranges
    CHECK(parse_plan(wire("m:p", Kind::Idle, {go_to("a.b-c_d", 1, 2147483647), job_at("x", 0, 2147483647, 1), job_at("y", 2147483647)}), p, problem));
    CHECK(p.windows[0].place == "a.b-c_d" && p.windows[1].work_minutes == 0 && p.windows[2].work_minutes == 2147483647);
}

void test_select() {
    const auto p = plan_of(kGoldenWire);
    CHECK_EQ(p->select(400), 0);   // inspect (0) over the all-day sit (-1)
    CHECK_EQ(p->select(800), 2);   // only the all-day window
    CHECK_EQ(p->select(100), 1);   // sleep (5), over midnight
    CHECK_EQ(p->select(1320), 1);
    CHECK_EQ(p->select(1319), 2);
    CHECK_EQ(p->select(359), 1);
    CHECK_EQ(p->select(360), 0);   // end-exclusive: the sleep window ends where the inspect window starts
    CHECK_EQ(p->select(720), 2);
    const auto tie = plan_of(wire("m:tie", Kind::Vanilla, {Window{300, 900, false, 0, Kind::Roam}, Window{0, 600, false, 0, Kind::Idle},
                                                            Window{850, 900, false, 1, Kind::Sit}}));
    CHECK_EQ(tie->select(400), 0);  // equal priority: the first written
    CHECK_EQ(tie->select(100), 1);
    CHECK_EQ(tie->select(860), 2);  // the higher priority, though written last
    CHECK_EQ(tie->select(1000), -1);
    CHECK(tie->task_at(-1) == Kind::Vanilla && tie->task_at(2) == Kind::Sit);
    const int64_t minute = kNsPerMinute, day = 1440 * minute;
    CHECK_EQ(minute_of(0), 0);
    CHECK_EQ(minute_of(minute - 1), 0);
    CHECK_EQ(minute_of(minute), 1);
    CHECK_EQ(minute_of(day - 1), 1439);
    CHECK_EQ(minute_of(day), 0);
    CHECK_EQ(minute_of(7 * day + 22 * 60 * minute + 59'999'999'999), 1320);
    CHECK_EQ(minute_of(-1), 1439);
    CHECK_EQ(minute_of(-day), 0);
}

// ------------------------------------------------------------------------------------------------- the game ----

struct Call {
    char what;  // 'D' SetDecision, 'S' SetState, 'F' FinishState, 'V' the game's chooser, 'Z' the game's sleep check
    uint8_t arg;
    bool operator==(const Call&) const = default;
};

struct Villager;
Engine* g_engine = nullptr;

// One villager's worker context, with the records the hooks read at the offsets of the real one.
struct Villager {
    alignas(16) uint8_t ctx[0x500] = {};
    uint8_t dyn[136] = {};
    uint8_t common[1688] = {};
    uint8_t tmpl[456] = {};
    uint8_t time[0x80] = {};
    uint8_t saved[48] = {};  // since 0.2.0-dev.32.3: ActiveNpcStateSaved (spawnPosition, his home, at +0)
    float command_home[3] = {0, 0, 0};  // a Reset command's position (the game writes it as his home after SetState(Start))
    std::vector<Call> calls;
    std::vector<std::thread::id> threads;
    int vanilla = 0, vanilla_phase2 = 0;
    bool sleep_allowed = false;
    bool base_adopts = true;  // false: the adoption boundary runs but leaves his home alone
    bool vanilla_checks_sleep = false;  // the game's chooser asks its sleep check first (as the real one does)
    uint8_t common_moved[1688] = {};    // where a write tracker moves NpcCommon to (copy on write), when the test asks
    bool move_common_on_mark = false;
    uint8_t command_state = 0;
    bool finish_to_decide = false;  // the game's FinishState goes straight to DecideTask (its chooser runs inside it)  // the game's ProcessCommands takes a command: 1 Start (a Reset), 7 Roam (a GoTo); 0 none
    uint8_t vanilla_previous_seen = 0xff, previous_at_first_decision = 0xff;
    // what the game's own code does inside the worker this step
    void (*script)(Villager&) = nullptr;
    uint8_t script_phase = 1;
    // set: the enter handler of this state calls the chooser again (a nested dispatch)
    uint8_t reenter_on = 0xff;
    bool finish_from_decide = true;
    bool fail_to_decide = false;  // since 1.0: a state that fails goes straight to DecideTask, as a failed Roam does in the game
    // since 1.0: the game's ProcessCommands walks the list the context points at instead of taking command_state, and what
    // it took: the first float of each command's position (the tests' name for it)
    bool walks_list = false;
    std::vector<int> took;

    explicit Villager(uint32_t npc_id) {
        put(0x1b0, dyn);
        put(0x300, common);
        put(0x450, tmpl);
        put(0x148, time);
        put(0x1e0, saved);
        // the write records' bookkeeping words (opaque to the hooks: copied to MarkWritten as they are)
        for (uint32_t base : {0x1b0u, 0x300u, 0x1e0u}) {
            const uint64_t a = base + 1, b = base + 2, c = base + 3;
            const uint16_t d = static_cast<uint16_t>(base + 4);
            const uint8_t e = static_cast<uint8_t>(base + 5);
            std::memcpy(ctx + base + 8, &a, 8);
            std::memcpy(ctx + base + 16, &b, 8);
            std::memcpy(ctx + base + 24, &c, 8);
            std::memcpy(ctx + base + 32, &d, 2);
            std::memcpy(ctx + base + 34, &e, 1);
        }
        std::memcpy(tmpl, &npc_id, 4);
        state() = native::DecideTask;
        previous() = native::DecideTask;
    }
    void put(uint32_t offset, void* p) { std::memcpy(ctx + offset, &p, sizeof p); }
    uint8_t& state() { return dyn[0]; }
    uint8_t& previous() { return dyn[1]; }
    uint8_t& decision() { return dyn[2]; }
    uint8_t& failures() { return common[0x68e]; }
    uint8_t* common_now() { uint8_t* p; std::memcpy(&p, ctx + 0x300, sizeof p); return p; }
    // the job's write trackers: a non-null object makes the hooks call MarkWritten for that record
    void trackers(bool on) {
        void* t1 = on ? static_cast<void*>(&dyn[0]) : nullptr;
        void* t2 = on ? static_cast<void*>(&common[0]) : nullptr;
        put(0x1b0 + 0x28, t1);
        put(0x300 + 0x28, t2);
        put(0x1e0 + 0x28, on ? static_cast<void*>(&saved[0]) : nullptr);
    }
    // his home (ActiveNpcStateSaved.spawnPosition), read through the context as the game does
    uint8_t* saved_now() { uint8_t* p; std::memcpy(&p, ctx + 0x1e0, sizeof p); return p; }
    uintptr_t saved_address() const { return reinterpret_cast<uintptr_t>(saved); }
    void set_home(float x, float y, float z) {
        const float h[3] = {x, y, z};
        std::memcpy(saved_now(), h, sizeof h);
    }
    bool home_is(float x, float y, float z) {
        float h[3];
        std::memcpy(h, saved_now(), sizeof h);
        return h[0] == x && h[1] == y && h[2] == z;
    }
    // NpcCommon.currentTargetPosition (since 0.2.0-dev.32.3's no-roam hold): a Roam's point, (0, 0, 0) for none
    void target(float x, float y, float z) {
        const float t[3] = {x, y, z};
        std::memcpy(common_now() + 0x64, t, sizeof t);
    }
    void hours(float sleep, float wake) {
        std::memcpy(common_now() + 0x50, &sleep, 4);
        std::memcpy(common_now() + 0x54, &wake, 4);
    }
    void now(int hour, int minute = 0) {
        const int64_t ns = (hour * 60LL + minute) * kNsPerMinute;
        std::memcpy(time + 0x48, &ns, 8);
    }
    uintptr_t dynamic() const { return reinterpret_cast<uintptr_t>(dyn); }
    static Villager& of(void* ctx) { return *reinterpret_cast<Villager*>(ctx); }
};
static_assert(offsetof(Villager, ctx) == 0);

// The state's handler, as the game's dispatch calls it.
void dispatch(Villager& v, uint8_t phase) {
    if (v.state() == native::DecideTask) g_engine->on_decide(v.ctx, phase);
}

// The game's transition table, as far as the tests walk it.
uint8_t target_of(uint8_t state, uint8_t condition, uint8_t decision) {
    if (condition == 1) return native::FinishTask;
    switch (state) {
        case native::DecideTask: return native::FindTarget;
        case native::FindTarget: return native::GoToTarget;
        case native::FindBed: return native::GoToTarget;
        case native::GoToTarget: return decision == native::WantsSit ? native::Sitting : decision == native::WantsSleep ? native::Sleep : native::Interacting;
        case native::FinishTask: return native::DecideTask;
        default: return native::FinishTask;
    }
}

void game_worker(void* ctx) {
    Villager& v = Villager::of(ctx);
    v.threads.push_back(std::this_thread::get_id());
    if (v.script) v.script(v);
}
void game_decide(void* ctx, uint8_t phase) {
    Villager& v = Villager::of(ctx);
    if (phase == native::PhaseExit) {
        ++v.vanilla_phase2;
        return;
    }
    ++v.vanilla;
    v.calls.push_back({'V', phase});
    v.vanilla_previous_seen = v.previous();
    if (v.vanilla_checks_sleep && g_engine->game.sleep_check(ctx)) return;  // it already took FindBed
    // the game's own choice, here always Idle
    g_engine->game.set_decision(ctx, native::WantsIdle);
    g_engine->game.set_state(ctx, native::Idle);
}
void game_set_decision(void* ctx, uint8_t decision) {
    Villager& v = Villager::of(ctx);
    v.calls.push_back({'D', decision});
    if (v.previous_at_first_decision == 0xff) v.previous_at_first_decision = v.previous();
    v.failures() = 0;
    v.decision() = decision;
}
void game_set_state(void* ctx, uint8_t state) {
    Villager& v = Villager::of(ctx);
    v.calls.push_back({'S', state});
    if (v.state() == state) return;
    dispatch(v, native::PhaseExit);
    const uint8_t old = v.state();
    v.state() = state;
    if (old != native::FinishTask) v.previous() = old;
    dispatch(v, native::PhaseEnter);
    if (v.reenter_on == state) g_engine->on_decide(ctx, native::PhaseEnter);
}
bool game_finish_state(void* ctx, uint8_t condition) {
    Villager& v = Villager::of(ctx);
    v.calls.push_back({'F', condition});
    if (condition == 1) ++v.failures();
    if (v.state() == native::DecideTask && !v.finish_from_decide) return false;
    const bool decide = condition == 0 ? v.finish_to_decide : v.fail_to_decide;
    const uint8_t to = decide && v.state() != native::DecideTask ? uint8_t{native::DecideTask} : target_of(v.state(), condition, v.decision());
    g_engine->game.set_state(ctx, to);
    return true;
}
bool game_sleep_check(void* ctx) {
    Villager& v = Villager::of(ctx);
    v.calls.push_back({'Z', 0});
    if (!v.sleep_allowed) return false;
    g_engine->game.set_decision(ctx, native::WantsSleep);
    g_engine->game.set_state(ctx, native::FindBed);
    return true;
}

// The entries: a call of the game's function goes through the service's own link first.
void entry_set_state(void* ctx, uint8_t state) { g_engine->on_set_state(ctx, state); }
bool entry_finish_state(void* ctx, uint8_t condition) { return g_engine->on_finish_state(ctx, condition); }
bool entry_sleep_check(void* ctx) { return g_engine->on_sleep_check(ctx); }
void game_mark_written(void* tracker, uint64_t a, uint64_t b, uint64_t c, uint16_t d, uint8_t e);
// ProcessCommands on the real list (S 0x1f6dd0): the first event with his NpcId, and no other. In Start only a Reset counts.
uint8_t command_of_the_list(Villager& v) {
    const uint8_t *list, *blocks;
    uint32_t count, mine, npc, type;
    uint16_t number;
    std::memcpy(&list, v.ctx + 0x4d8, sizeof list);
    std::memcpy(&blocks, list + 0x30, sizeof blocks);
    std::memcpy(&count, list + 0x18, sizeof count);
    std::memcpy(&number, list + 0x40, sizeof number);
    std::memcpy(&mine, v.tmpl, sizeof mine);
    for (uint32_t i = 0, at = 0; i < count; ++i, at += 72) {
        if (at + 72 > 0x7f8) std::memcpy(&number, blocks + (number - 1) * 0x800 + 2, sizeof number), at = 0;
        const uint8_t* event = blocks + (number - 1) * 0x800 + 8 + at;
        std::memcpy(&npc, event + 12, sizeof npc);
        if (npc != mine) continue;
        std::memcpy(&type, event + 8, sizeof type);
        std::memcpy(v.command_home, event + 16, sizeof v.command_home);
        v.took.push_back(static_cast<int>(v.command_home[0]));
        if (type == 0) return native::Start;
        return v.state() == native::Start ? 0 : native::Roam;
    }
    return 0;
}
void game_commands(void* ctx) {
    Villager& v = Villager::of(ctx);
    if (v.walks_list) v.command_state = command_of_the_list(v);
    v.calls.push_back({'C', v.command_state});
    if (v.command_state) g_engine->game.set_state(ctx, v.command_state);
    // a Reset writes the command's position into his home after SetState(Start) (S 0x1f3664), tracked
    if (v.command_state == native::Start && (v.command_home[0] || v.command_home[1] || v.command_home[2])) {
        uint8_t* t;
        std::memcpy(&t, v.ctx + 0x1e0 + 0x28, sizeof t);
        if (t) game_mark_written(t, 0, 0, 0, 0, 0);
        v.set_home(v.command_home[0], v.command_home[1], v.command_home[2]);
    }
}
void entry_commands(void* ctx) { g_engine->on_commands(ctx); }

// MarkWritten: what each call got. The tracker names the record (the stub's trackers are the records' first bytes).
struct Mark {
    char record;  // 'd' DynamicActiveNpcState, 'c' NpcCommon
    uint64_t a, b, c;
    uint16_t d;
    uint8_t e;
};
thread_local std::vector<Mark> t_marks;
thread_local Villager* t_marked = nullptr;  // the villager whose trackers these are (for the copy-on-write move)
void game_mark_written(void* tracker, uint64_t a, uint64_t b, uint64_t c, uint16_t d, uint8_t e) {
    Villager& v = *t_marked;
    const char record = tracker == &v.dyn[0] ? 'd' : tracker == &v.common[0] ? 'c' : tracker == &v.saved[0] ? 's' : '?';
    t_marks.push_back({record, a, b, c, d, e});
    // a tracker may give the record new storage: the copy is the record from now on
    if (record == 'c' && v.move_common_on_mark && v.common_now() == v.common) {
        std::memcpy(v.common_moved, v.common, sizeof v.common);
        v.put(0x300, v.common_moved);
    }
}
std::string marks_seen() {
    std::string s;
    for (const Mark& m : t_marks) s += m.record;
    return s;
}

void game_adopt(void* ctx);

struct World {
    Engine engine;
    std::vector<std::unique_ptr<Runtime>> runtimes;
    std::vector<Bind> binds;
    uint64_t step = 0;

    World() {
        engine.layout = Layout{0x1b0, 0x300, 0x450, 0x148, 0x48, 0, 1, 2, 0x1d8, 0x328, 0, 0x50, 0x54, 0x10, 0x64, 0x1e0, 0x208,
                               0x4d8, 0x40, 0x30, 0x18, 0x0b};  // since 1.0: the command list and the talk bits
        engine.game = Game{&game_worker,        &game_decide,       &game_set_state,   &game_finish_state, &game_set_decision,
                           &entry_set_state,    &entry_finish_state, &entry_sleep_check, &game_sleep_check,  &game_mark_written,
                           &game_commands, &game_adopt};
        g_engine = &engine;
    }
    Runtime& bind(Villager& v, const std::string& plan, bool active = true, uintptr_t dynamic = 1) {
        uint32_t npc;
        std::memcpy(&npc, v.tmpl, 4);
        runtimes.push_back(std::make_unique<Runtime>());
        binds.push_back(Bind{npc, dynamic == 1 ? v.dynamic() : dynamic, plan_of(plan), active, runtimes.back().get()});
        return *runtimes.back();
    }
    // Kiln's hold on the villager (since 0.2.0-dev.31.33): the hold's own plan, always active; skip_worker (since
    // 0.2.0-dev.31.33): a hold with KILN_ROUTINES_HOLD_SKIP_WORKER (a fighting villager)
    Runtime& hold(Villager& v, bool skip_worker = false, uintptr_t dynamic = 1, uint32_t flags = 0) {
        uint32_t npc;
        std::memcpy(&npc, v.tmpl, 4);
        runtimes.push_back(std::make_unique<Runtime>());
        Bind b{npc, dynamic == 1 ? v.dynamic() : dynamic, hold_plan(), true, runtimes.back().get()};
        b.hold = true;
        b.skip_worker = skip_worker || (flags & KILN_ROUTINES_HOLD_SKIP_WORKER);
        b.get_up = (flags & KILN_ROUTINES_HOLD_GET_UP) != 0;    // since 0.2.0-dev.32.3
        b.no_roam = (flags & KILN_ROUTINES_HOLD_NO_ROAM) != 0;  // since 0.2.0-dev.32.3
        b.keep_home = (flags & KILN_ROUTINES_HOLD_KEEP_HOME) != 0;  // since 0.2.0-dev.32.3
        b.saved = v.saved_address();
        b.keep = runtimes.back().get();
        if (flags & KILN_ROUTINES_HOLD_PASSIVE) b.hold = false, b.active = false;
        binds.push_back(b);
        return *runtimes.back();
    }
    // since 0.2.0-dev.32.3: a released KEEP_HOME hold's tail (the game decides; his home is kept)
    Runtime& tail(Villager& v) {
        uint32_t npc;
        std::memcpy(&npc, v.tmpl, 4);
        runtimes.push_back(std::make_unique<Runtime>());
        Bind b{npc, v.dynamic(), hold_plan(), false, runtimes.back().get()};
        b.keep_home = b.tail = true;
        b.saved = v.saved_address();
        b.keep = runtimes.back().get();
        binds.push_back(b);
        return *runtimes.back();
    }
    void pre() { engine.publish(binds, ++step); }
    // one worker update: the dispatch of the villager's state with `phase`
    void update(Villager& v, uint8_t phase = native::PhaseUpdate) {
        t_marked = &v;
        v.script_phase = phase;
        v.script = [](Villager& x) { dispatch(x, x.script_phase); };
        engine.on_worker(v.ctx);
    }
    void run(Villager& v, void (*script)(Villager&)) {
        t_marked = &v;
        v.script = script;
        engine.on_worker(v.ctx);
    }
};

std::vector<Call> calls(std::initializer_list<Call> c) { return c; }

struct Seen {
    TaskState from, to;
    Reason reason;
    Kind task;
    bool operator==(const Seen&) const = default;
};
std::vector<Seen> events(Runtime& rt) {
    std::vector<Seen> out;
    for (uint32_t i = 0; i < rt.n_events; ++i) out.push_back({rt.events[i].from, rt.events[i].to, rt.events[i].reason, rt.events[i].task});
    rt.n_events = 0;
    return out;
}

// -------------------------------------------------------------------------------------------------- hooks ----

void test_unowned_passes_through() {
    World w;
    Villager a(0x1111), b(0x2222);
    w.bind(a, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    // nothing published yet: the game's code
    w.update(a);
    CHECK_EQ(a.vanilla, 1);
    w.pre();
    // a villager without an assignment: every phase runs the game's code once, and nothing else is called
    for (uint8_t phase : {uint8_t{0}, uint8_t{1}, uint8_t{3}, uint8_t{4}}) {
        b.state() = native::DecideTask;
        b.calls.clear();
        w.update(b, phase);
        CHECK(b.calls == calls({{'V', phase}, {'D', native::WantsIdle}, {'S', native::Idle}}));
    }
    CHECK_EQ(b.vanilla, 4);
    b.state() = native::DecideTask;
    w.update(b, native::PhaseExit);
    CHECK_EQ(b.vanilla_phase2, 1 + 4);  // the four SetState calls above left DecideTask through its exit phase too
    CHECK_EQ(w.engine.stats.owned.load(), 0u);
    CHECK_EQ(w.engine.invocations(), 0u);
    // the hooks outside any worker call (another program calling the setters): the game's code
    Villager c(0x1111);
    w.engine.on_decide(c.ctx, 1);
    CHECK_EQ(c.vanilla, 1);
    w.engine.on_set_state(c.ctx, native::Roam);
    CHECK(w.engine.on_finish_state(c.ctx, 0));
    CHECK_EQ(w.runtimes[0]->n_events, 0u);
}

void test_stale_and_foreign() {
    World w;
    Villager a(0x1111);
    Runtime& rt = w.bind(a, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}), true, a.dynamic() + 136);  // Pre saw another address
    w.pre();
    w.update(a);
    CHECK_EQ(a.vanilla, 1);
    CHECK_EQ(w.engine.stats.stale.load(), 1u);
    CHECK_EQ(rt.n_events, 0u);
    // the same villager in another world (a hosted game's client copy): the same NpcId, its own records
    w.binds[0].dynamic = a.dynamic();
    w.pre();
    Villager replica(0x1111);
    w.update(replica);
    CHECK_EQ(replica.vanilla, 1);
    CHECK_EQ(w.engine.stats.stale.load(), 2u);
    // and the real one is owned in the same step
    a.state() = native::DecideTask;
    w.update(a);
    CHECK_EQ(a.vanilla, 1);
    CHECK(a.state() == native::Roam);
    // a villager Pre did not find (address 0) is not in the list at all
    w.binds[0].dynamic = 0;
    w.pre();
    a.state() = native::DecideTask;
    w.update(a);
    CHECK_EQ(a.vanilla, 2);
    // the world stopped: nothing is owned
    w.binds[0].dynamic = a.dynamic();
    w.pre();
    w.engine.clear();
    CHECK(w.engine.empty());
    a.state() = native::DecideTask;
    w.update(a);
    CHECK_EQ(a.vanilla, 3);
    // a context without its records
    w.pre();
    Villager broken(0x1111);
    broken.put(0x450, nullptr);
    w.update(broken);
    CHECK_EQ(broken.vanilla, 1);
}

void test_tasks_use_the_games_setters() {
    struct Case {
        Kind kind;
        std::vector<Call> want;
        uint8_t state;
    };
    const Case cases[] = {
        {Kind::Idle, calls({{'D', native::WantsIdle}, {'S', native::Idle}}), native::Idle},
        {Kind::Roam, calls({{'D', native::WantsRoam}, {'S', native::Roam}}), native::Roam},
        {Kind::Sit, calls({{'D', native::WantsSit}, {'F', 0}, {'S', native::FindTarget}}), native::FindTarget},
        {Kind::Inspect, calls({{'D', native::WantsInteract}, {'F', 0}, {'S', native::FindTarget}}), native::FindTarget},
        {Kind::Vanilla, calls({{'V', 1}, {'D', native::WantsIdle}, {'S', native::Idle}}), native::Idle},
    };
    for (const Case& c : cases) {
        World w;
        Villager v(7);
        Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(c.kind)}));
        w.pre();
        v.failures() = 9;
        w.update(v);
        CHECK(v.calls == c.want);
        CHECK(v.state() == c.state && v.previous() == native::DecideTask);
        CHECK_EQ(v.failures(), 0);  // the game's SetDecision cleared them: the hooks wrote nothing themselves
        CHECK_EQ(v.vanilla, c.kind == Kind::Vanilla ? 1 : 0);
        CHECK(rt.task == c.kind && rt.window == 0 && rt.invocation == 1 && rt.native_state == c.state);
        CHECK(events(rt) == (std::vector<Seen>{{TaskState::None, TaskState::Chosen, Reason::None, c.kind},
                                                {TaskState::Chosen, TaskState::Started, Reason::None, c.kind}}));
    }
}

void test_phases() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle));
    w.pre();
    // 2: the game's (a no-op there), nothing chosen
    w.update(v, native::PhaseExit);
    CHECK_EQ(v.vanilla_phase2, 1);
    CHECK(v.calls.empty() && rt.invocation == 0);
    // 3: the pause is recorded; neither the game's chooser nor a choice
    w.update(v, native::PhasePause);
    CHECK(rt.paused && v.calls.empty() && rt.invocation == 0 && v.vanilla == 0);
    CHECK_EQ(w.engine.stats.paused.load(), 1u);
    // 4: the resume chooses
    w.update(v, native::PhaseResume);
    CHECK(!rt.paused && rt.invocation == 1 && v.state() == native::Idle);
    // 0 and 1 choose
    for (uint8_t phase : {uint8_t{0}, uint8_t{1}}) {
        World x;
        Villager y(7);
        Runtime& r = x.bind(y, wire("m:day", Kind::Roam));
        x.pre();
        x.update(y, phase);
        CHECK(r.invocation == 1 && y.state() == native::Roam && y.vanilla == 0);
    }
}

void test_suspended_runs_the_game() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Roam), false);
    w.pre();
    w.update(v);
    CHECK_EQ(v.vanilla, 1);
    CHECK(rt.invocation == 0 && rt.n_events == 0);
    CHECK_EQ(rt.native_state, native::Idle);  // still watched: the state the game took is known
}

void test_previous_state_survives_finish_task() {
    // Idle -> FinishTask -> DecideTask: the game leaves previousState at Idle when it leaves FinishTask, and the
    // chooser (the game's own weights look at it) must find it so. The plan's window is vanilla here, so the game's
    // chooser itself reports what it saw.
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {Window{0, 600, false, 0, Kind::Idle}, Window{600, 1200, false, 0, Kind::Vanilla}}));
    w.pre();
    v.now(1);
    w.update(v);
    CHECK(v.state() == native::Idle && v.previous() == native::DecideTask);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // the idle is over
    CHECK(v.state() == native::FinishTask && v.previous() == native::Idle);
    CHECK(events(rt).back() == (Seen{TaskState::Started, TaskState::Completed, Reason::None, Kind::Idle}));
    v.now(11);
    v.calls.clear();
    v.previous_at_first_decision = 0xff;
    // FinishTask finishes: SetState(DecideTask) enters the chooser in phase 0, inside the game's own FinishState
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK_EQ(v.vanilla, 1);
    CHECK_EQ(v.vanilla_previous_seen, native::Idle);
    CHECK(rt.task == Kind::Vanilla && rt.window == 1);
    // and with a task of the plan: the first setter runs while previousState is still Idle
    World x;
    Villager y(7);
    x.bind(y, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    x.pre();
    y.state() = native::FinishTask;
    y.previous() = native::Idle;
    x.run(y, [](Villager& z) { g_engine->game.finish_state(z.ctx, 0); });
    CHECK_EQ(y.previous_at_first_decision, native::Idle);
    CHECK(y.state() == native::Roam && y.previous() == native::DecideTask);
    CHECK(y.calls == calls({{'F', 0}, {'S', native::DecideTask}, {'D', native::WantsRoam}, {'S', native::Roam}}));
}

void test_nested_set_state_does_not_choose_again() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    w.pre();
    v.reenter_on = native::Roam;  // Roam's enter handler dispatches the chooser again, inside the chooser's SetState
    w.update(v);
    CHECK_EQ(w.engine.stats.nested.load(), 1u);
    CHECK_EQ(w.engine.stats.decisions.load(), 1u);
    CHECK(rt.invocation == 1 && v.vanilla == 0);
    CHECK(v.calls == calls({{'D', native::WantsRoam}, {'S', native::Roam}}));
    // the exit phase of DecideTask ran inside that SetState: the game's no-op, not a choice
    CHECK_EQ(v.vanilla_phase2, 1);
    CHECK_EQ(events(rt).size(), 2u);
    // the next worker call starts clean: the flag was the call's, not the thread's for good
    v.reenter_on = 0xff;
    v.state() = native::DecideTask;
    w.update(v);
    CHECK_EQ(w.engine.stats.decisions.load(), 2u);
}

void test_sleep() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Sleep)}));
    w.pre();
    // the game does not allow sleep now: refused, and the fallback is a task of its own
    w.update(v);
    CHECK(v.calls == calls({{'Z', 0}, {'D', native::WantsIdle}, {'S', native::Idle}}));
    CHECK(rt.task == Kind::Idle && rt.window == -1 && rt.invocation == 2);
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::None, TaskState::Chosen, Reason::None, Kind::Sleep},
                                            {TaskState::Chosen, TaskState::Refused, Reason::SleepNotAllowed, Kind::Sleep},
                                            {TaskState::None, TaskState::Chosen, Reason::None, Kind::Idle},
                                            {TaskState::Chosen, TaskState::Started, Reason::None, Kind::Idle}}));
    // it does: its own check took FindBed; the hooks add no setter of their own
    v.state() = native::DecideTask;
    v.calls.clear();
    v.sleep_allowed = true;
    w.update(v);
    CHECK(v.calls == calls({{'Z', 0}, {'D', native::WantsSleep}, {'S', native::FindBed}}));
    CHECK(rt.task == Kind::Sleep && rt.window == 0 && rt.state == TaskState::Started && rt.native_state == native::FindBed);
    events(rt);
    // FindBed -> GoToTarget -> Sleep -> done: completed only when the sleep itself finishes
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(v.state() == native::Sleep && rt.state == TaskState::Started && rt.n_events == 0);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Started, TaskState::Completed, Reason::None, Kind::Sleep}}));
}

void test_task_tracking() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Sit)}));
    w.pre();
    w.update(v);
    events(rt);
    // the target search fails: refused, and the next decision in this window takes the fallback once
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 1); });
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Started, TaskState::Refused, Reason::TaskFailed, Kind::Sit}}));
    CHECK_EQ(v.failures(), 1);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // FinishTask -> DecideTask, which decides
    CHECK(rt.task == Kind::Idle && rt.window == -1 && v.state() == native::Idle);
    events(rt);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Started, TaskState::Completed, Reason::None, Kind::Idle}}));
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // decides again: the window's task once more
    CHECK(rt.task == Kind::Sit && rt.window == 0 && v.state() == native::FindTarget);
    events(rt);
    // FindTarget and GoToTarget finish: progress, no event; Sitting finishes: completed
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(v.state() == native::Sitting && rt.n_events == 0 && rt.native_state == native::Sitting);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Started, TaskState::Completed, Reason::None, Kind::Sit}}));

    // a safety state takes the villager: suspended, never completed
    World x;
    Villager y(7);
    Runtime& r = x.bind(y, wire("m:day", Kind::Idle, {all_day(Kind::Inspect)}));
    x.pre();
    x.update(y);
    events(r);
    for (uint8_t safety : {native::AvoidWater, native::AvoidBuildingCursor, native::InsideWater}) {
        r.state = TaskState::Started;
        x.run(y, safety == native::AvoidWater    ? +[](Villager& z) { g_engine->game.set_state(z.ctx, native::AvoidWater); }
                 : safety == native::InsideWater ? +[](Villager& z) { g_engine->game.set_state(z.ctx, native::InsideWater); }
                                                 : +[](Villager& z) { g_engine->game.set_state(z.ctx, native::AvoidBuildingCursor); });
        CHECK(events(r) == (std::vector<Seen>{{TaskState::Started, TaskState::Suspended, Reason::Safety, Kind::Inspect}}));
        CHECK_EQ(r.native_state, safety);
    }
    // a finish in a state that is not the task's says nothing about the task
    r.state = TaskState::Started;
    x.run(y, [](Villager& z) { g_engine->game.finish_state(z.ctx, 0); });
    CHECK_EQ(r.n_events, 0u);

    // FinishState has nowhere to go from DecideTask: refused, the fallback next time
    World n;
    Villager m(7);
    Runtime& q = n.bind(m, wire("m:day", Kind::Roam, {all_day(Kind::Sit)}));
    n.pre();
    m.finish_from_decide = false;
    n.update(m);
    CHECK(events(q) == (std::vector<Seen>{{TaskState::None, TaskState::Chosen, Reason::None, Kind::Sit},
                                           {TaskState::Chosen, TaskState::Refused, Reason::NoTransition, Kind::Sit}}));
    CHECK(m.state() == native::DecideTask);
    n.update(m);
    CHECK(q.task == Kind::Roam && q.window == -1 && m.state() == native::Roam);

    // something else took the villager before the task ended (a command, the way home): the next decision closes it
    World i;
    Villager j(7);
    Runtime& k = i.bind(j, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    i.pre();
    i.update(j);
    events(k);
    j.state() = native::DecideTask;
    i.update(j);
    CHECK(events(k).front() == (Seen{TaskState::Started, TaskState::Suspended, Reason::Interrupted, Kind::Roam}));
    // the game's own choice has no end the hooks can name: the next decision is its end
    World e;
    Villager f(7);
    Runtime& g = e.bind(f, wire("m:day", Kind::Vanilla));
    e.pre();
    e.update(f);
    events(g);
    e.run(f, [](Villager& z) { g_engine->game.finish_state(z.ctx, 1); });
    CHECK_EQ(g.n_events, 0u);
    f.state() = native::DecideTask;
    e.update(f);
    CHECK(events(g).front() == (Seen{TaskState::Started, TaskState::Completed, Reason::None, Kind::Vanilla}));
}

void test_event_overflow_keeps_the_newest() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle));
    w.pre();
    for (int i = 0; i < 12; ++i) {
        v.state() = native::DecideTask;
        w.update(v);
    }
    // 12 decisions in one step: 2 + 11 * 3 changes
    CHECK_EQ(rt.n_events, Runtime::kEvents);
    CHECK_EQ(rt.dropped, 2u + 11 * 3 - Runtime::kEvents);
    CHECK(rt.events[Runtime::kEvents - 1].to == TaskState::Started && rt.events[Runtime::kEvents - 1].invocation == 12);
    CHECK(rt.state == TaskState::Started && rt.invocation == 12);
}

// hold_flags() is an any-thread query; Post can lower KEEP_HOME/PASSIVE after a context mismatch.
void test_hold_flags_threads() {
    Engine e;
    Book book(e);
    std::atomic<bool> go{false};
    bool valid = true;
    std::thread reader([&] {
        while (!go.load(std::memory_order_acquire)) {}
        for (int i = 0; i < 100000; ++i) {
            const uint32_t flags = book.hold_flags_taken();
            if (flags != kHoldFlags && flags != (kHoldFlags & ~kKeepHomeFlags)) valid = false;
        }
    });
    std::thread writer([&] {
        go.store(true, std::memory_order_release);
        for (int i = 0; i < 100000; ++i)
            book.set_hold_flags(i % 2 ? kHoldFlags : kHoldFlags & ~kKeepHomeFlags);
    });
    reader.join();
    writer.join();
    CHECK(valid);
}

// Each villager on its own thread, many steps; the list is published again between the steps, as Pre does.
void test_threads() {
    constexpr int kVillagers = 8, kSteps = 300;
    test_hold_flags_threads();
    World w;
    std::vector<std::unique_ptr<Villager>> all;
    std::vector<Runtime*> rts;
    for (int i = 0; i < kVillagers; ++i) {
        all.push_back(std::make_unique<Villager>(100 + i));
        rts.push_back(&w.bind(*all.back(), wire("m:day", i % 2 ? Kind::Roam : Kind::Idle, {Window{0, 720, false, 0, i % 2 ? Kind::Idle : Kind::Sit}})));
    }
    Villager stranger(999);
    for (int step = 0; step < kSteps; ++step) {
        w.pre();
        std::vector<std::thread> jobs;
        for (int i = 0; i < kVillagers; ++i)
            jobs.emplace_back([&, i] {
                Villager& v = *all[i];
                v.now(step % 24);
                v.state() = native::DecideTask;
                v.script_phase = 1;
                v.script = [](Villager& x) { dispatch(x, x.script_phase); };
                w.engine.on_worker(v.ctx);
            });
        jobs.emplace_back([&] {
            stranger.state() = native::DecideTask;
            stranger.script_phase = 1;
            stranger.script = [](Villager& x) { dispatch(x, x.script_phase); };
            w.engine.on_worker(stranger.ctx);
        });
        for (auto& j : jobs) j.join();
        for (Runtime* rt : rts) rt->n_events = 0, rt->dropped = 0;  // Post
    }
    uint64_t decisions = 0;
    for (int i = 0; i < kVillagers; ++i) {
        CHECK_EQ(all[i]->vanilla, 0);
        CHECK_EQ(rts[i]->decisions, static_cast<uint64_t>(kSteps));
        decisions += rts[i]->decisions;
        // each villager's own plan decided, whatever ran beside it
        const Kind last = rts[i]->task;
        CHECK(last == (i % 2 ? Kind::Idle : Kind::Sit));  // the last step is hour 11: inside the window
    }
    CHECK_EQ(stranger.vanilla, kSteps);
    CHECK_EQ(w.engine.invocations(), decisions);
    CHECK_EQ(w.engine.stats.owned.load(), static_cast<uint64_t>(kVillagers) * kSteps);
    std::printf("threads: %d villagers on their own threads for %d steps, %llu decisions\n", kVillagers, kSteps,
                static_cast<unsigned long long>(decisions));
}


// ------------------------------------------------------------------------------- S4: SleepCheck and keep-awake ----

// The interrupt pass before a state's update asks the sleep check; what it answered is kept here.
thread_local int t_answer = -1;
void interrupt_pass(Villager& x) { t_answer = g_engine->game.sleep_check(x.ctx) ? 1 : 0; }
int count(const std::vector<Call>& c, char what) {
    int n = 0;
    for (const Call& k : c) n += k.what == what;
    return n;
}

void test_sleep_check_runs_once_per_decision() {
    // The S3 defect: a Sleep the game does not allow, then a vanilla fallback whose chooser asks the sleep check again
    // (exit and enter handlers behind a yes would run twice). The game's check runs once; the second call hears "no".
    World w;
    Villager v(7);
    v.vanilla_checks_sleep = true;
    Runtime& rt = w.bind(v, wire("m:day", Kind::Vanilla, {all_day(Kind::Sleep)}));
    w.pre();
    w.update(v);
    CHECK_EQ(count(v.calls, 'Z'), 1);
    CHECK(v.calls == calls({{'Z', 0}, {'V', 1}, {'D', native::WantsIdle}, {'S', native::Idle}}));
    CHECK_EQ(w.engine.stats.sleep_repeats.load(), 1u);
    CHECK(rt.task == Kind::Vanilla && rt.window == -1 && v.state() == native::Idle);
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::None, TaskState::Chosen, Reason::None, Kind::Sleep},
                                            {TaskState::Chosen, TaskState::Refused, Reason::SleepNotAllowed, Kind::Sleep},
                                            {TaskState::None, TaskState::Chosen, Reason::None, Kind::Vanilla},
                                            {TaskState::Chosen, TaskState::Started, Reason::None, Kind::Vanilla}}));
    // the next decision asks afresh: now the game allows it, once, and its own check took FindBed
    v.state() = native::DecideTask;
    v.calls.clear();
    v.sleep_allowed = true;
    w.update(v);
    CHECK(v.calls == calls({{'Z', 0}, {'D', native::WantsSleep}, {'S', native::FindBed}}));
    CHECK(rt.task == Kind::Sleep && rt.state == TaskState::Started);
    // a window whose task is the game's own choice: its chooser asks once, as without Kiln
    World x;
    Villager y(8);
    y.vanilla_checks_sleep = true;
    y.sleep_allowed = true;
    x.bind(y, wire("m:day", Kind::Idle, {all_day(Kind::Vanilla)}));
    x.pre();
    x.update(y);
    CHECK(y.calls == calls({{'V', 1}, {'Z', 0}, {'D', native::WantsSleep}, {'S', native::FindBed}}));
    CHECK_EQ(x.engine.stats.sleep_repeats.load(), 0u);
}

void test_sleep_check_is_the_games_where_it_should_be() {
    // not owned, suspended, not decided yet when the current window wants Vanilla or Sleep, the game's own choice,
    // Sleep: the game's check, exactly once, nothing else
    struct Case {
        const char* name;
        Kind window;
        bool active, bound, decide;
    };
    const Case cases[] = {{"unowned", Kind::Idle, true, false, false},
                          {"suspended", Kind::Idle, false, true, true},
                          {"not decided (vanilla)", Kind::Vanilla, true, true, false},
                          {"not decided (sleep)", Kind::Sleep, true, true, false},
                          {"vanilla", Kind::Vanilla, true, true, true},
                          {"sleep", Kind::Sleep, true, true, true}};
    for (const Case& c : cases) {
        World w;
        Villager v(7);
        v.trackers(true);
        v.sleep_allowed = c.window == Kind::Sleep;  // the Sleep task's decision took FindBed
        if (c.bound) w.bind(v, wire("m:day", Kind::Idle, {all_day(c.window)}), c.active);
        w.pre();
        if (c.decide) w.update(v);
        v.calls.clear();
        t_marks.clear();
        v.sleep_allowed = false;
        w.run(v, &interrupt_pass);
        if (count(v.calls, 'Z') != 1 || !t_marks.empty() || t_answer != 0) {
            ++g_fail;
            std::printf("FAIL sleep check for %s: %d game checks, marks \"%s\"\n", c.name, count(v.calls, 'Z'), marks_seen().c_str());
        } else ++g_pass;
    }
    // and when the game says yes there, it puts the villager to bed itself, as without Kiln
    World w;
    Villager v(7);
    w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Vanilla)}));
    w.pre();
    w.update(v);
    v.calls.clear();
    v.sleep_allowed = true;
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 1 && v.calls == calls({{'Z', 0}, {'D', native::WantsSleep}, {'S', native::FindBed}}));
}

// A villager whose plan has it Idle at night, with the game's sleep check wanting it in bed.
struct Awake {
    World w;
    Villager v{7};
    Runtime* rt = nullptr;
    Awake(Kind task = Kind::Idle) {
        rt = &w.bind(v, wire("m:day", Kind::Idle, {all_day(task)}));
        w.pre();
        w.update(v);
        events(*rt);
        v.sleep_allowed = true;
        v.trackers(true);
        v.hours(21.0f, 6.0f);
        v.now(23);
        v.failures() = 42;
        v.calls.clear();
        t_marks.clear();
    }
    void pass() {
        t_marks.clear();
        v.calls.clear();
        w.run(v, &interrupt_pass);
    }
};

void test_keep_awake_prefix() {
    for (Kind task : {Kind::Idle, Kind::Roam, Kind::Sit, Kind::Inspect}) {
        Awake a(task);
        const uint8_t state = a.v.state(), previous = a.v.previous(), decision = a.v.decision();
        a.v.state() = native::Idle;  // where the interrupt pass finds it (Sit and Inspect start in FindTarget)
        a.pass();
        CHECK_EQ(t_answer, 0);
        CHECK(a.v.calls.empty());  // neither the game's check nor a setter
        CHECK(marks_seen() == "dcc");
        CHECK(a.v.state() == native::Idle && a.v.previous() == previous && a.v.decision() == decision && a.v.failures() == 42);
        CHECK_EQ(a.rt->n_events, 0u);
        (void)state;
    }
    // MarkWritten gets each record's tracker and its bookkeeping words as they are
    Awake a;
    a.pass();
    CHECK(t_marks.size() == 3 && t_marks[0].a == 0x1b1 && t_marks[0].b == 0x1b2 && t_marks[0].c == 0x1b3 && t_marks[0].d == 0x1b4 &&
          t_marks[0].e == 0xb5 && t_marks[1].a == 0x301 && t_marks[2].c == 0x303 && t_marks[2].d == 0x304 && t_marks[2].e == 0x05);
    CHECK_EQ(a.w.engine.stats.kept_awake.load(), 1u);
    CHECK_EQ(a.w.engine.stats.marks.load(), 3u);
}

void test_keep_awake_forced_window_flag() {
    // the game's forced sleep window (flag 0x10 in NpcCommon's first byte) goes once now is past the wake hour
    struct Case {
        int hour, minute;
        bool cleared;
        const char* marks;
    };
    const Case cases[] = {{5, 59, false, "dcccc"}, {6, 0, false, "dcccc"}, {6, 1, true, "dccccc"}, {12, 0, true, "dccccc"}};
    for (const Case& c : cases) {
        Awake a;
        a.v.common[0] = 0x10 | 0x01;
        a.v.now(c.hour, c.minute);
        a.pass();
        CHECK_EQ(t_answer, 0);
        if (marks_seen() != c.marks || (a.v.common[0] == 0x01) != c.cleared || !(a.v.common[0] & 0x01)) {
            ++g_fail;
            std::printf("FAIL forced window at %02d:%02d: marks \"%s\", flags 0x%02x\n", c.hour, c.minute, marks_seen().c_str(), a.v.common[0]);
        } else ++g_pass;
        CHECK(a.v.calls.empty() && a.v.failures() == 42 && a.v.state() == native::Idle && a.v.decision() == native::WantsIdle);
    }
    // the flag and the wake hour are read again after the marks: with a record the tracker moved, the write goes to the
    // record's new storage and the old copy is left alone
    Awake m;
    m.v.common[0] = 0x10;
    m.v.move_common_on_mark = true;
    m.v.now(7);
    m.pass();
    CHECK(m.v.common_now() == m.v.common_moved);
    CHECK_EQ(m.v.common_moved[0], 0);
    CHECK_EQ(m.v.common[0], 0x10);
    // no tracker in this job: no MarkWritten call, the same write
    Awake n;
    n.v.trackers(false);
    n.v.common[0] = 0x10;
    n.v.now(7);
    n.pass();
    CHECK(t_marks.empty() && n.v.common[0] == 0 && t_answer == 0);
    CHECK_EQ(n.w.engine.stats.marks.load(), 0u);
}

void test_keep_awake_every_state() {
    // all 18 states, with a decision of Idle and of Sleep, a forced window that has run out and trackers on
    for (uint8_t s = 0; s < native::StateCount; ++s)
        for (uint8_t decision : {uint8_t{native::WantsIdle}, uint8_t{native::WantsSleep}}) {
            Awake a;
            a.v.common[0] = 0x10;
            a.v.now(7);
            a.v.state() = s;
            a.v.decision() = decision;
            a.pass();
            const bool go_to = s == native::GoToTarget;
            const bool full = s == native::Idle || s == native::DecideTask || s == native::Roam || (go_to && decision != native::WantsSleep);
            // GoToTarget marks the dynamic record a second time before it reads the decision
            const std::string want = std::string(go_to ? "dd" : "d") + (full ? "ccccc" : "");
            if (marks_seen() != want || a.v.common[0] != (full ? 0 : 0x10) || t_answer != 0 || !a.v.calls.empty() || a.v.state() != s ||
                a.v.decision() != decision || a.v.failures() != 42) {
                ++g_fail;
                std::printf("FAIL keep-awake in state %u decision %u: marks \"%s\" (want \"%s\"), flags 0x%02x, answer %d\n", s, decision,
                            marks_seen().c_str(), want.c_str(), a.v.common[0], t_answer);
            } else ++g_pass;
        }
}

void test_keep_awake_until_the_next_decision() {
    // a Sleep window that begins while an Idle of the plan runs: no bed until the idle is over, then the game's own
    // check at the decision, once
    World w;
    Villager v(7);
    w.bind(v, wire("m:day", Kind::Idle, {Window{360, 1320, false, 0, Kind::Idle}, Window{1320, 360, false, 0, Kind::Sleep}}));
    w.pre();
    v.now(21, 59);
    w.update(v);
    CHECK(v.state() == native::Idle);
    v.sleep_allowed = true;
    v.now(22, 0);
    v.calls.clear();
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && v.calls.empty() && v.state() == native::Idle);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // the idle is over
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // FinishTask -> DecideTask: the plan decides
    CHECK_EQ(count(v.calls, 'Z'), 1);
    CHECK(v.state() == native::FindBed && v.decision() == native::WantsSleep);
    // in bed the plan's task is Sleep: the interrupt pass is the game's again
    v.calls.clear();
    w.run(v, &interrupt_pass);
    CHECK_EQ(count(v.calls, 'Z'), 1);
}

// ------------------------------------------------------------------------------------ S5: manual commands, restore ----

void test_manual_command_suspends() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    w.pre();
    w.update(v);
    events(rt);
    // a Reset (state Start) while the plan's Roam runs: suspended at once; the chooser in the same call is the game's
    v.command_state = 1;
    v.calls.clear();
    w.run(v, [](Villager& x) {
        entry_commands(x.ctx);
        x.state() = native::DecideTask;  // the game's Start hands over to DecideTask (as far as this test needs)
        dispatch(x, native::PhaseUpdate);
    });
    CHECK(rt.manual);
    CHECK_EQ(v.vanilla, 1);
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Started, TaskState::Suspended, Reason::ManualSuspended, Kind::Roam}}));
    CHECK_EQ(w.engine.stats.manual.load(), 1u);
    // a GoTo (Roam, the state it may already be in) counts too; a SetState outside ProcessCommands does not
    World x;
    Villager y(8);
    Runtime& r = x.bind(y, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    x.pre();
    x.update(y);
    y.command_state = native::Roam;
    x.run(y, [](Villager& z) { entry_commands(z.ctx); });
    CHECK(r.manual);
    World n;
    Villager m(9);
    Runtime& q = n.bind(m, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    n.pre();
    n.update(m);
    n.run(m, [](Villager& z) { g_engine->game.set_state(z.ctx, native::AvoidWater); });
    m.command_state = 0;
    n.run(m, [](Villager& z) { entry_commands(z.ctx); });  // no command for it: nothing
    CHECK(!q.manual);
    // a villager without a routine, and a suspended one: the command is the game's business only
    World u;
    Villager free_one(10), held(11);
    Runtime& h = u.bind(held, wire("m:day", Kind::Idle), false);
    u.pre();
    free_one.command_state = 1;
    held.command_state = 1;
    u.run(free_one, [](Villager& z) { entry_commands(z.ctx); });
    u.run(held, [](Villager& z) { entry_commands(z.ctx); });
    CHECK(!h.manual && u.engine.stats.manual.load() == 0);
    CHECK(free_one.state() == 1 && held.state() == 1);
}

void test_sleep_check_after_a_command_is_the_games() {
    Awake a;
    a.v.command_state = 1;
    a.w.run(a.v, [](Villager& x) { entry_commands(x.ctx); });
    a.v.state() = native::Idle;
    a.pass();
    CHECK_EQ(count(a.v.calls, 'Z'), 1);
    CHECK(t_marks.empty());
}

void test_finish_that_enters_the_chooser_is_the_old_tasks() {
    // FinishState(Sitting) whose SetState enters DecideTask at once: the plan chooses the next sit inside that call; the
    // finish must not be credited to the new invocation (the reviewer's harness case)
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Sit)}));
    w.pre();
    w.update(v);
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // FindTarget -> GoToTarget
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // GoToTarget -> Sitting
    CHECK(v.state() == native::Sitting);
    events(rt);
    const uint64_t first = rt.invocation;
    v.finish_to_decide = true;
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK_EQ(rt.invocation, first + 1);
    const auto seen = events(rt);
    bool credited = false;
    for (uint32_t i = 0; i < seen.size(); ++i) credited = credited || seen[i].to == TaskState::Completed;
    CHECK(!credited);
    CHECK(rt.state == TaskState::Started && rt.task == Kind::Sit);
}

void test_resume_drops_a_command_in_flight() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
    w.binds[0].resumed = true;  // the Resume was made at this step's Pre
    w.pre();
    w.update(v);
    v.command_state = native::Roam;  // a Follow's GoTo sent before the Resume
    w.run(v, [](Villager& x) { entry_commands(x.ctx); });
    CHECK(!rt.manual);
    CHECK_EQ(w.engine.stats.dropped_intents.load(), 1u);
    w.binds[0].resumed = false;  // the next step: a new command suspends again
    w.pre();
    w.run(v, [](Villager& x) { entry_commands(x.ctx); });
    CHECK(rt.manual);
}


// ------------------------------------------------------------------------- since 0.2.0-dev.31.33: Kiln's holds ----

void test_hold_plan() {
    const auto& p = hold_plan();
    CHECK(p && p->windows.size() == 1 && p->windows[0].all_day && p->windows[0].task == Kind::Idle && p->fallback == Kind::Idle);
    CHECK(p->key == "kiln:hold" && p->mod == "kiln");
    CHECK(p.get() == hold_plan().get());  // one plan for every hold, made once
}

void test_hold_stands_at_every_decision() {
    // a held villager takes no choice of the game's at a decision (no roam, sit, inspect, socializing, no sleep check):
    // it stands, in the game's own Idle, through the game's setters
    World w;
    Villager v(7);
    v.vanilla_checks_sleep = true;
    v.sleep_allowed = true;
    Runtime& rt = w.hold(v);
    w.pre();
    w.update(v);
    CHECK(v.calls == calls({{'D', native::WantsIdle}, {'S', native::Idle}}));
    CHECK(v.vanilla == 0 && v.state() == native::Idle && rt.task == Kind::Idle);
    // the idle ends; FinishTask -> DecideTask: it stands again
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(v.state() == native::Idle && v.vanilla == 0 && count(v.calls, 'Z') == 0);
}

void test_hold_keeps_awake_from_the_start() {
    // the interrupt pass before the hold's first decision (the villager still walks the GoTo that brought it, or lies
    // in bed): no bed, the keep-awake prefix, at night too
    World w;
    Villager v(7);
    w.hold(v);
    w.pre();
    v.state() = native::Roam;
    v.decision() = native::WantsRoam;
    v.sleep_allowed = true;
    v.trackers(true);
    v.hours(21.0f, 6.0f);
    v.now(23);
    v.calls.clear();
    t_marks.clear();
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && count(v.calls, 'Z') == 0 && v.state() == native::Roam);
    CHECK(!t_marks.empty());  // the game's own "no" path's marks
    CHECK_EQ(w.engine.stats.held_awake.load(), 1u);
}

void test_hold_takes_commands_without_suspending() {
    // the hold's own GoTo (Kiln re-sends one when the villager is off its spot) and a Reset are the game's to take; a hold
    // has no routine to suspend
    World w;
    Villager v(7);
    Runtime& rt = w.hold(v);
    w.pre();
    w.update(v);
    v.command_state = native::Roam;
    w.run(v, [](Villager& x) { entry_commands(x.ctx); });
    CHECK(!rt.manual && v.state() == native::Roam);
    CHECK_EQ(w.engine.stats.manual.load(), 0u);
    // the GoTo's walk ends: the next decision is the hold's again
    v.command_state = 0;
    v.state() = native::DecideTask;
    w.update(v);
    CHECK(v.state() == native::Idle && v.vanilla == 0);
}

// ------------------------------------------------------- since 0.2.0-dev.31.33: a hold that skips the worker ----

void test_skip_worker_hold_runs_no_worker() {
    // Kiln.Creatures' villager combat: while his combat body's enemy brain moves him, the game's villager worker does
    // not run for him at all (no command, no interrupt pass, no state machine, no way home)
    World w;
    Villager v(7), u(8), s(9);
    Runtime& rt = w.hold(v, true);
    w.hold(u);
    Runtime& stale = w.hold(s, true, 0x1234);  // another world's copy of the villager: the game's code runs
    w.pre();
    v.state() = native::Roam;
    v.command_state = 1;  // a Reset (state Start) waits for him: not taken while the worker is skipped
    w.run(v, [](Villager& x) {
        entry_commands(x.ctx);
        dispatch(x, native::PhaseUpdate);
    });
    CHECK(v.threads.empty() && v.calls.empty() && v.state() == native::Roam);
    CHECK(rt.n_events == 0 && rt.decisions == 0 && !rt.manual);
    CHECK_EQ(w.engine.stats.skipped_workers.load(), 1u);
    CHECK_EQ(w.engine.stats.owned.load(), 0u);
    // a hold without the flag runs the worker: it stands at its decision
    w.update(u);
    CHECK(u.threads.size() == 1 && u.state() == native::Idle);
    // the stale copy: the game's worker, no skip
    w.update(s);
    CHECK(s.threads.size() == 1 && stale.decisions == 0);
    CHECK_EQ(w.engine.stats.skipped_workers.load(), 1u);
    CHECK_EQ(w.engine.stats.stale.load(), 1u);
}

// ---------------------------------------- since 0.2.0-dev.32.3 (Living Legends #48): a hold that gets him up ----

void test_get_up_hold_finishes_sleep_the_games_way() {
    // Follow on a villager asleep in his bed: Kiln's GoTo took him out of Sleep where he lay (the bed's sleep slot, where
    // Sleep's update teleported him: S 0x1f7580) and skipped FinishTask, whose teleport puts him back beside the bed
    // (ActiveNpcStateSaved.teleportPositionAfterFinishing, S 0x1fc5ef): he stood on the bed. With
    // KILN_ROUTINES_HOLD_GET_UP the hold finishes his Sleep at the interrupt pass with the game's FinishState, and the
    // game's own FinishTask follows (its sequence, the bedside, then DecideTask: the hold's Idle).
    World w;
    Villager v(7), plain(8), routine(9);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_GET_UP);
    w.hold(plain);
    w.bind(routine, wire("t:sleep", Kind::Idle, {all_day(Kind::Sleep)}));
    w.pre();
    for (Villager* x : {&v, &plain, &routine}) {
        x->state() = native::Sleep;
        x->trackers(true);
        x->calls.clear();
    }
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0);
    CHECK(v.calls == calls({{'F', 0}, {'S', native::FinishTask}}));
    CHECK(v.state() == native::FinishTask);
    CHECK_EQ(w.engine.stats.got_up.load(), 1u);
    // FinishTask goes on (the game's sequence, then the bedside): no second finish, and the keep-awake answer stays no
    v.calls.clear();
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && v.calls.empty() && v.state() == native::FinishTask);
    CHECK_EQ(w.engine.stats.got_up.load(), 1u);
    // FinishTask ends in DecideTask: the hold stands him in Idle
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(v.state() == native::Idle && v.vanilla == 0);
    // a hold without the flag, and a routine whose window is Sleep: their Sleep stays the game's
    w.run(plain, &interrupt_pass);
    CHECK(plain.state() == native::Sleep && count(plain.calls, 'F') == 0);
    w.run(routine, &interrupt_pass);
    CHECK(routine.state() == native::Sleep && count(routine.calls, 'F') == 0);
    CHECK_EQ(w.engine.stats.got_up.load(), 1u);
}

void test_get_up_hold_leaves_other_states_alone() {
    // awake (Idle, Roam, a walk to bed already taken off by the keep-awake prefix): nothing is finished
    World w;
    Villager v(7);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_GET_UP);
    w.pre();
    v.trackers(true);
    for (uint8_t st : {native::Idle, native::Roam, native::FindBed, native::Sitting, native::FinishTask}) {
        v.state() = st;
        v.calls.clear();
        w.run(v, &interrupt_pass);
        CHECK(t_answer == 0 && count(v.calls, 'F') == 0 && v.state() == st);
    }
    CHECK_EQ(w.engine.stats.got_up.load(), 0u);
}

// ------------------------------------- since 0.2.0-dev.32.3 (Living Legends #50): a hold the game's roam never takes ----

void test_no_roam_hold_stands_instead_of_the_games_own_roam() {
    // The game enters Roam by itself after WaitingCloseToPlayer (a player near: the transition table's success), after a
    // seat (FinishTask, S 0x1fc620) and after the way home (S 0x1fe7c3); Roam's enter then picks a random point around
    // his home (S 0x1ec460) when no target is set. A follower walked off toward home and back (#50: pacing near a player
    // who stands). With KILN_ROUTINES_HOLD_NO_ROAM that Roam is the game's Idle; a GoTo (a command) still roams.
    World w;
    Villager v(7), plain(8);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_NO_ROAM);
    w.hold(plain);
    w.pre();
    w.update(v);
    w.update(plain);
    CHECK(v.state() == native::Idle && plain.state() == native::Idle);
    v.state() = native::WaitingCloseToPlayer;
    plain.state() = native::WaitingCloseToPlayer;
    auto roam = [](Villager& x) { g_engine->game.set_state(x.ctx, native::Roam); };
    w.run(v, roam);
    CHECK(v.state() == native::Idle);
    CHECK_EQ(w.engine.stats.roams_stood.load(), 1u);
    w.run(plain, roam);
    CHECK(plain.state() == native::Roam);
    // a GoTo is a command: it roams to its point
    v.command_state = native::Roam;
    w.run(v, [](Villager& x) { entry_commands(x.ctx); });
    CHECK(v.state() == native::Roam);
    CHECK_EQ(w.engine.stats.roams_stood.load(), 1u);
    // a routine's villager is the game's
    Villager r(9);
    World w2;
    w2.bind(r, wire("t:idle", Kind::Idle, {all_day(Kind::Idle)}));
    w2.pre();
    r.state() = native::WaitingCloseToPlayer;
    w2.run(r, roam);
    CHECK(r.state() == native::Roam);
}

void test_no_roam_hold_stands_where_a_walk_dropped_its_target() {
    // A GoTo whose point the walker cannot reach: its step clears NpcCommon.currentTargetPosition (S 0x1ee45c, 0x1ee49c)
    // and keeps Roam, whose next update then picks a random point around his home (S 0x1fd64d -> 0x1ec460): the
    // follower walked home from a bridge. With KILN_ROUTINES_HOLD_NO_ROAM the interrupt pass before that update (its
    // SleepCheck) turns such a Roam into Idle: he stands where his walk ended.
    World w;
    Villager v(7), plain(8);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_NO_ROAM);
    w.hold(plain);
    w.pre();
    for (Villager* x : {&v, &plain}) {
        x->trackers(true);
        x->state() = native::Roam;
        x->decision() = native::WantsRoam;
        x->target(1200.5f, 40.0f, 800.25f);
    }
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && v.state() == native::Roam);  // a walk with a point: his
    v.target(0, 0, 0);
    plain.target(0, 0, 0);
    v.calls.clear();
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && v.state() == native::Idle);
    CHECK(v.calls == calls({{'S', native::Idle}}));
    CHECK_EQ(w.engine.stats.roams_stood.load(), 1u);
    w.run(plain, &interrupt_pass);
    CHECK(plain.state() == native::Roam);
    // Idle already: nothing more
    w.run(v, &interrupt_pass);
    CHECK(v.state() == native::Idle);
    CHECK_EQ(w.engine.stats.roams_stood.load(), 1u);
}


void test_no_roam_preserves_targets_the_game_does_not_consider_zero() {
    World w;
    Villager v(7);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_NO_ROAM);
    w.pre();
    v.trackers(true);
    // The game's float comparison against zero uses FLT_EPSILON (S 0x47680), not a millimetre. A nonzero command
    // target near the world origin is still a walk: only the game's own "no point" is allowed to become Idle.
    for (float x : {0.0001f, 0x1p-22f}) {
        v.state() = native::Roam;
        v.target(x, 0, 0);
        w.run(v, &interrupt_pass);
        CHECK(v.state() == native::Roam);
    }
    v.state() = native::Roam;
    v.target(0x1p-23f, 0, 0);  // equality is included by the game's compare
    w.run(v, &interrupt_pass);
    CHECK(v.state() == native::Idle);
}

// ------------------------------ since 0.2.0-dev.32.3 (Living Legends #51): a hold that keeps his home in a player base ----

// The game's base adoption (S 0x1f55f0, C 0x458e90), in the worker's player-near branch before the interrupt pass: more
// than 150 m from home inside a player base, his position becomes his home, through the tracked getter (S 0x1ef500).
void game_adopt(void* ctx) {
    Villager& x = Villager::of(ctx);
    if (!x.base_adopts) return;
    uint8_t* t;
    std::memcpy(&t, x.ctx + 0x1e0 + 0x28, sizeof t);
    if (t) game_mark_written(t, 0, 0, 0, 0, 0);
    x.set_home(5071.25f, 863.0f, 4767.25f);  // the Flame Altar Cade stood beside
}
void adopt(Villager& x) { g_engine->on_adopt(x.ctx); }
thread_local bool t_home_at_fsm = false;  // what the state machine (its way home, then npc_bed) read: the kept home
void adoption_update(Villager& x) {
    adopt(x);
    interrupt_pass(x);
    t_home_at_fsm = x.home_is(3229.0f, 834.5f, 2062.4f);
}

void test_keep_home_puts_the_home_back_in_the_same_update() {
    // R2/R5: his home read the altar again 3 s after a put-back. The rule fires at every update while he stands there;
    // with KILN_ROUTINES_HOLD_KEEP_HOME the home is put back at the interrupt pass, before the state machine reads it,
    // every time, through the record's write tracker
    World w;
    Villager v(7);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME);
    w.pre();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    for (int i = 0; i < 5; ++i) {
        t_marks.clear();
        t_home_at_fsm = false;
        w.run(v, &adoption_update);
        CHECK(t_home_at_fsm);
        CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));
        CHECK(marks_seen().find('s') != std::string::npos);
    }
    CHECK_EQ(w.engine.stats.homes_kept.load(), 5u);
    // an update whose interrupt pass returned early (water, a talk): put back after the worker
    w.run(v, &adopt);
    CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));
    CHECK_EQ(w.engine.stats.homes_kept.load(), 6u);
}

void test_keep_home_precedes_the_fsm_when_the_interrupt_pass_returns_early() {
    World w;
    Villager v(7);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME);
    w.pre();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    t_home_at_fsm = false;
    w.run(v, [](Villager& x) {
        adopt(x);
        // Water, a dialogue or the building cursor returns before SleepCheck. The worker nevertheless calls the FSM
        // (S 0x1f797a / C 0x45ca1a), whose leash reads spawnPosition (S 0x1fe70a / C 0x465fa3).
        g_engine->game.set_state(x.ctx, native::AvoidBuildingCursor);
        t_home_at_fsm = x.home_is(3229.0f, 834.5f, 2062.4f);
    });
    CHECK(t_home_at_fsm);
    CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));
}

void test_keep_home_takes_a_reset_and_a_mods_home() {
    // a Reset (the summon tool, Villager.Teleport) is the command's home; a mod's Villager.SetHome lands between updates
    // (kiln.world's tracked write): each is the home kept from then on, no write war with Kiln itself
    World w;
    Villager v(7);
    w.hold(v, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME);
    w.pre();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    v.command_state = native::Start;
    v.command_home[0] = 100.0f, v.command_home[1] = 50.0f, v.command_home[2] = 200.0f;
    w.run(v, [](Villager& x) {
        entry_commands(x.ctx);
        interrupt_pass(x);
    });
    CHECK(v.home_is(100.0f, 50.0f, 200.0f));
    v.command_state = 0;
    w.run(v, [](Villager& x) {
        adopt(x);
        interrupt_pass(x);
    });
    CHECK(v.home_is(100.0f, 50.0f, 200.0f));
    v.set_home(300.0f, 60.0f, 400.0f);  // Villager.SetHome, between updates
    w.run(v, [](Villager& x) {
        adopt(x);
        interrupt_pass(x);
    });
    CHECK(v.home_is(300.0f, 60.0f, 400.0f));
    CHECK_EQ(w.engine.stats.homes_kept.load(), 2u);
}

void test_keep_home_off_without_the_flag_the_layout_or_the_record() {
    // without the flag, on a build whose routines.keep_home is off (no ctx.saved), with a context record that is not the
    // ActiveNpcStateSaved Pre saw, and for a villager with no home (the game's Start gives him one): the game's
    World w;
    Villager plain(7), other(8), none(9);
    w.hold(plain);
    w.hold(other, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME);
    w.binds.back().saved = 0x1234;
    w.hold(none, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME);
    w.pre();
    for (Villager* x : {&plain, &other}) {
        x->trackers(true);
        x->set_home(3229.0f, 834.5f, 2062.4f);
        w.run(*x, [](Villager& y) {
            adopt(y);
            interrupt_pass(y);
        });
        CHECK(x->home_is(5071.25f, 863.0f, 4767.25f));
    }
    CHECK_EQ(w.engine.stats.home_mismatches.load(), 1u);
    none.trackers(true);
    w.run(none, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    CHECK(none.home_is(5071.25f, 863.0f, 4767.25f));
    // a changed build: the layout has no ctx.saved
    World w2;
    Villager v(10);
    w2.engine.layout.ctx_saved = w2.engine.layout.ctx_saved_tracker = 0;
    w2.hold(v, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME);
    w2.pre();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    w2.run(v, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    CHECK(v.home_is(5071.25f, 863.0f, 4767.25f));
    CHECK_EQ(w2.engine.stats.homes_kept.load(), 0u);
}

void test_keep_home_tail_lets_the_game_decide_and_ends_when_left_alone() {
    // after the hold: the game decides (its chooser, its sleep check), his home is kept while the rule still fires (so the
    // game's way home, measured from the real home, takes him there), and the first update with a player near that
    // leaves it alone ends the tail
    World w;
    Villager v(7);
    Runtime& rt = w.tail(v);
    w.pre();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    v.vanilla_checks_sleep = false;
    w.update(v);  // DecideTask: the game's chooser
    CHECK(v.vanilla == 1);
    w.run(v, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    CHECK(v.home_is(3229.0f, 834.5f, 2062.4f) && !rt.tail_done);
    // The game's chooser can ask SleepCheck again in the same update. Seeing our restored value is not evidence that
    // adoption left it alone: only the adoption boundary may end the tail.
    w.run(v, &interrupt_pass);
    CHECK(!rt.tail_done);
    CHECK(count(v.calls, 'Z') >= 1);  // the sleep check is the game's
    v.base_adopts = false;
    w.run(v, [](Villager& x) { adopt(x); interrupt_pass(x); });  // home again: the rule left him alone
    CHECK(rt.tail_done);
}

void test_keep_home_threads() {
    constexpr int kVillagers = 8, kSteps = 100;
    World w;
    std::vector<std::unique_ptr<Villager>> villagers;
    for (int i = 0; i < kVillagers; ++i) {
        auto& v = *villagers.emplace_back(std::make_unique<Villager>(100 + i));
        v.trackers(true);
        v.set_home(3229.0f, 834.5f, 2062.4f);
        if (i % 3 == 0) w.tail(v);
        else w.hold(v, false, 1, KILN_ROUTINES_HOLD_KEEP_HOME | (i % 3 == 1 ? KILN_ROUTINES_HOLD_PASSIVE :
                    KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM));
    }
    for (int step = 0; step < kSteps; ++step) {
        w.pre();
        std::vector<std::thread> jobs;
        for (auto& v : villagers) jobs.emplace_back([&, x = v.get()] {
            // The game's adoption write and Kiln's restore execute on the same owning worker. Different villagers'
            // record pointers, trackers, snapshots and runtime/tail bookkeeping must stay independent.
            t_marked = x;
            x->state() = native::Idle;
            x->script = &adoption_update;
            w.engine.on_worker(x->ctx);
        });
        for (auto& job : jobs) job.join();  // Post is after the game's worker barrier
        for (auto& v : villagers) CHECK(v->home_is(3229.0f, 834.5f, 2062.4f));
    }
    CHECK_EQ(w.engine.stats.homes_kept.load(), static_cast<uint64_t>(kVillagers) * kSteps);
}

void test_passive_keep_home_hold_decides_nothing() {
    // a Stay's hold: PASSIVE | KEEP_HOME. The game (or his routine) decides, his sleep check is the game's, his home is kept
    World w;
    Villager v(7);
    Runtime& rt = w.hold(v, false, 1, KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME);
    w.pre();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    w.update(v);
    CHECK(v.vanilla == 1 && rt.decisions == 0);
    v.sleep_allowed = true;
    v.state() = native::Idle;
    w.run(v, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));
    CHECK(v.state() == native::FindBed);  // the game's yes: he goes to bed
}

}  // namespace

// fix-hold-walk (dev.32, INT3g's lab): the counters line while the world runs. A held villager counts owned, sleep checks
// and held awake at every update, so the line came every 250 steps (~4.2 s at the server's 60 a second, 860 lines an
// hour per server) though nothing happened; the comment said about every 10 s while something changes.
void test_counter_log() {
    Stats s;
    CounterLog log;
    int lines = 0;
    auto update = [&](int villagers) {  // one step of held villagers standing at their spot: the per-update counts only
        for (int v = 0; v < villagers; ++v) {
            s.workers.fetch_add(1);
            s.owned.fetch_add(1);
            s.commands.fetch_add(1);
            s.sleep_checks.fetch_add(1);
            s.held_awake.fetch_add(1);
            s.kept_awake.fetch_add(1);
            s.marks.fetch_add(3);
            s.skipped_workers.fetch_add(1);
            s.rested_workers.fetch_add(1);
        }
    };
    uint64_t step = 0;
    for (; step < 60 * 120; ++step) {  // two minutes of two held villagers
        update(2);
        if (log.due(step, s)) ++lines;
    }
    CHECK_EQ(lines, 0);
    CHECK(kCounterLogSteps >= 540 && kCounterLogSteps <= 660);  // about 10 s at 60 steps a second
    // something happens (a decision): one line at the next look, then none while nothing more does
    std::vector<uint64_t> at;
    s.decisions.fetch_add(1);
    for (uint64_t i = 0; i < 3 * kCounterLogSteps; ++i, ++step) {
        update(2);
        if (log.due(step, s)) at.push_back(step);
    }
    CHECK_EQ(at.size(), 1u);
    // a decision every few steps: a line at most every kCounterLogSteps
    at.clear();
    for (uint64_t i = 0; i < 4 * kCounterLogSteps; ++i, ++step) {
        update(2);
        if (i % 5 == 0) s.decisions.fetch_add(1);
        if (log.due(step, s)) at.push_back(step);
    }
    CHECK(at.size() >= 3 && at.size() <= 5);
    for (size_t i = 1; i < at.size(); ++i) CHECK(at[i] - at[i - 1] >= kCounterLogSteps);
    for (auto* c : {&s.paused, &s.resumes, &s.nested, &s.sleep_repeats, &s.manual, &s.dropped_intents, &s.stale}) {
        c->fetch_add(1);
        bool line = false;
        for (uint64_t i = 0; i <= kCounterLogSteps; ++i, ++step) line = log.due(step, s) || line;
        CHECK(line);
    }
    // the world-stop line still comes for a world where villagers were only held
    Stats quiet;
    quiet.owned.fetch_add(1);
    CHECK(counters_total(quiet) != 0);
}

void test_state();  // state_test part, below
void test_rest_worker();


// ------------------------------------------------------------------------------------- since 1.0: travel ----

// One place for the bind's travel window 0 (and any other window index given).
void place(World& w, Villager& v, float x, float y, float z, uint32_t serial = 1, bool at = false, size_t windows = 1, int32_t index = 0) {
    uint32_t npc;
    std::memcpy(&npc, v.tmpl, 4);
    for (Bind& b : w.binds)
        if (b.npc_id == npc && !b.hold) {
            b.places.resize(windows);
            Place& p = b.places[static_cast<size_t>(index)];
            p.set = true;
            p.pos[0] = x, p.pos[1] = y, p.pos[2] = z;
            p.serial = serial;
            p.at = at;
            p.refusal = Reason::PlaceMissing;
        }
}
bool target_is(Villager& v, float x, float y, float z) {
    float t[3];
    std::memcpy(t, v.common_now() + 0x64, sizeof t);
    return t[0] == x && t[1] == y && t[2] == z;
}

void test_travel_walks_the_games_way() {
    // A goTo decision is the game's GoTo command without a command: the decision Roam, SetState(Roam), then the target
    // through NpcCommon's write tracker (S 0x1f347a, 0x1f353c). Nothing teleports him; no event says he arrived.
    World w;
    Villager v(7);
    v.trackers(true);
    Runtime& rt = w.bind(v, wire("m:go", Kind::Idle, {go_to("market")}));
    place(w, v, 120.5f, 30.0f, -40.25f);
    w.pre();
    t_marks.clear();
    v.calls.clear();
    w.update(v);
    CHECK(v.calls == calls({{'D', native::WantsRoam}, {'S', native::Roam}}));
    CHECK(marks_seen() == "c");
    CHECK(target_is(v, 120.5f, 30.0f, -40.25f));
    CHECK(rt.task == Kind::GoTo && rt.state == TaskState::Started && rt.walking && rt.aim_serial == 1u);
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::None, TaskState::Chosen, Reason::None, Kind::GoTo},
                                           {TaskState::Chosen, TaskState::Started, Reason::None, Kind::GoTo}}));
    CHECK_EQ(w.engine.stats.walks.load(), 1u);
    // the interrupt pass: awake, the walk goes on
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && v.state() == native::Roam && target_is(v, 120.5f, 30.0f, -40.25f));
    // a Roam the game enters by itself during the walk (a player's talk ended, its way home): Roam's enter picked a point
    // around his home; the place's point goes back in, without a SetState of the service's
    v.target(3, 0, 3);
    v.calls.clear();
    w.run(v, [](Villager& x) { g_engine->game.set_state(x.ctx, native::Roam); });
    CHECK(target_is(v, 120.5f, 30.0f, -40.25f) && v.calls == calls({{'S', native::Roam}}));
    CHECK_EQ(w.engine.stats.reaims.load(), 1u);
    // the walker reached its point: noted, never an arrival by itself (Pre judges from the server's position)
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
    CHECK(rt.walk == static_cast<uint8_t>(Walk::Arrived) && !rt.walking && rt.state == TaskState::Started && rt.n_events == 0);
    // a failed walk is noted as such
    rt.walking = true;
    v.state() = native::Roam;
    w.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 1); });
    CHECK(rt.walk == static_cast<uint8_t>(Walk::Failed) && rt.state == TaskState::Started && rt.n_events == 0);
    // a manual command during the walk suspends the routine, as for any task
    World c;
    Villager m(8);
    Runtime& r = c.bind(m, wire("m:go", Kind::Idle, {go_to("market")}));
    place(c, m, 50, 0, 50);
    c.pre();
    c.update(m);
    events(r);
    m.command_state = native::Roam;
    c.run(m, [](Villager& x) { entry_commands(x.ctx); });
    CHECK(r.manual);
    CHECK(events(r) == (std::vector<Seen>{{TaskState::Started, TaskState::Suspended, Reason::ManualSuspended, Kind::GoTo}}));
    // a command's Roam is the command's: the place is not written over it
    m.target(9, 9, 9);
    c.run(m, [](Villager& x) { entry_commands(x.ctx); });
    CHECK(target_is(m, 9, 9, 9));
}

void test_travel_stands_when_there_and_refuses_without_a_place() {
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:go", Kind::Roam, {go_to("market")}));
    place(w, v, 10, 0, 10, 1, true);  // Pre saw him there
    w.pre();
    v.calls.clear();
    w.update(v);
    CHECK(v.calls == calls({{'D', native::WantsIdle}, {'S', native::Idle}}));
    CHECK(rt.state == TaskState::Started && !rt.walking && w.engine.stats.walks.load() == 0u);
    // no place under that name for him: refused, the fallback once, the window again after
    World x;
    Villager y(8);
    Runtime& r = x.bind(y, wire("m:go", Kind::Roam, {go_to("market")}));
    x.pre();
    x.update(y);
    CHECK(events(r) == (std::vector<Seen>{{TaskState::None, TaskState::Chosen, Reason::None, Kind::GoTo},
                                          {TaskState::Chosen, TaskState::Refused, Reason::PlaceMissing, Kind::GoTo}}));
    CHECK(y.state() == native::DecideTask);
    x.update(y);
    CHECK(r.task == Kind::Roam && r.window == -1 && y.state() == native::Roam);
    // a place set to none with a why: that why
    World a;
    Villager b(9);
    Runtime& q = a.bind(b, wire("m:go", Kind::Idle, {go_to("market")}));
    a.binds.back().places.resize(1);
    a.binds.back().places[0].refusal = Reason::TargetGone;
    a.pre();
    a.update(b);
    CHECK(events(q).back() == (Seen{TaskState::Chosen, TaskState::Refused, Reason::TargetGone, Kind::GoTo}));
    // without the target's offset (an older layout) a walk is never made up: refused
    World o;
    o.engine.layout.common_target = 0;
    Villager n(10);
    Runtime& u = o.bind(n, wire("m:go", Kind::Idle, {go_to("market")}));
    place(o, n, 1, 2, 3);
    o.pre();
    o.update(n);
    CHECK(events(u).back() == (Seen{TaskState::Chosen, TaskState::Refused, Reason::Unreachable, Kind::GoTo}));
}

void test_travel_steers_at_the_interrupt_pass() {
    // the walker gave the point up (it wrote (0, 0, 0) and keeps Roam): the walk ends where he stands, Pre judges it
    World w;
    Villager v(7);
    v.trackers(true);
    Runtime& rt = w.bind(v, wire("m:go", Kind::Idle, {go_to("market")}));
    place(w, v, 100, 0, 100);
    w.pre();
    w.update(v);
    events(rt);
    v.target(0, 0, 0);
    w.run(v, &interrupt_pass);
    CHECK(v.state() == native::Idle && rt.walk == static_cast<uint8_t>(Walk::Dropped) && !rt.walking && rt.state == TaskState::Started);
    CHECK_EQ(w.engine.stats.walks_dropped.load(), 1u);
    // the place moved (a new serial at Pre): the walk aims again, from Idle or Roam
    place(w, v, 140, 0, 90, 2);
    w.pre();
    v.calls.clear();
    w.run(v, &interrupt_pass);
    CHECK(v.state() == native::Roam && target_is(v, 140, 0, 90) && rt.aim_serial == 2u && rt.walking && rt.walk == 0);
    CHECK(v.calls == calls({{'D', native::WantsRoam}, {'S', native::Roam}}));
    CHECK_EQ(w.engine.stats.reaims.load(), 1u);
    w.run(v, &interrupt_pass);  // the same place: nothing more
    CHECK_EQ(w.engine.stats.reaims.load(), 1u);
    // the place withdrawn with a why while he walks: suspended with it at his next update, standing where he is
    w.binds.back().places[0].set = false;
    w.binds.back().places[0].refusal = Reason::TargetGone;
    w.pre();
    w.run(v, &interrupt_pass);
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Started, TaskState::Suspended, Reason::TargetGone, Kind::GoTo}}));
    CHECK(v.state() == native::Idle && !rt.walking);
    // a suspended task: steering stops
    w.run(v, &interrupt_pass);
    CHECK_EQ(rt.n_events, 0u);
}

void test_travel_work_and_arrival_go_on_through_idle_cycles() {
    // A job Working (Pre saw him at the station) and a goTo that arrived: the game's Idle runs out and asks again; the
    // same window, the place where he stands: he stands again under the same invocation, no event.
    for (Kind kind : {Kind::Job, Kind::GoTo}) {
        World w;
        Villager v(7);
        Runtime& rt = w.bind(v, wire("m:work", Kind::Idle, {kind == Kind::Job ? job_at("mill") : go_to("market")}));
        place(w, v, 10, 0, 10, 1, true);
        w.pre();
        w.update(v);
        const uint64_t invocation = rt.invocation;
        events(rt);
        rt.push(kind == Kind::Job ? TaskState::Working : TaskState::Completed, Reason::None);  // as Pre makes it
        events(rt);
        v.state() = native::DecideTask;
        v.calls.clear();
        w.update(v);
        CHECK(rt.invocation == invocation && rt.n_events == 0 && v.state() == native::Idle);
        CHECK(v.calls == calls({{'D', native::WantsIdle}, {'S', native::Idle}}));
        // he is no longer there: a new invocation walks him back
        place(w, v, 10, 0, 10, 1, false);
        w.pre();
        v.state() = native::DecideTask;
        w.update(v);
        CHECK(rt.invocation != invocation && v.state() == native::Roam && rt.walking);
        if (kind == Kind::Job) CHECK(events(rt).front() == (Seen{TaskState::Working, TaskState::Suspended, Reason::Interrupted, Kind::Job}));
    }
    // a job at work keeps him awake, as any task of the plan but Sleep; a safety state suspends it
    World w;
    Villager v(7);
    Runtime& rt = w.bind(v, wire("m:work", Kind::Idle, {job_at("mill")}));
    place(w, v, 10, 0, 10, 1, true);
    w.pre();
    w.update(v);
    rt.push(TaskState::Working, Reason::None);
    events(rt);
    w.run(v, &interrupt_pass);
    CHECK(t_answer == 0 && rt.state == TaskState::Working);
    w.run(v, [](Villager& x) { g_engine->game.set_state(x.ctx, native::AvoidWater); });
    CHECK(events(rt) == (std::vector<Seen>{{TaskState::Working, TaskState::Suspended, Reason::Safety, Kind::Job}}));
}

int main(int argc, char** argv) {
    if (argc > 1 && !std::strcmp(argv[1], "threads")) {
        test_threads();
        test_keep_home_threads();
        test_rest_worker();
        std::printf("kiln.routines (threads): %d passed, %d failed\n", g_pass, g_fail);
        return g_fail ? 1 : 0;
    }
    test_sha256();
    test_plan_golden();
    test_plan_refusals();
    test_plan_travel();
    test_select();
    test_unowned_passes_through();
    test_stale_and_foreign();
    test_tasks_use_the_games_setters();
    test_phases();
    test_suspended_runs_the_game();
    test_previous_state_survives_finish_task();
    test_nested_set_state_does_not_choose_again();
    test_sleep();
    test_task_tracking();
    test_event_overflow_keeps_the_newest();
    test_sleep_check_runs_once_per_decision();
    test_sleep_check_is_the_games_where_it_should_be();
    test_keep_awake_prefix();
    test_keep_awake_forced_window_flag();
    test_keep_awake_every_state();
    test_keep_awake_until_the_next_decision();
    test_manual_command_suspends();
    test_sleep_check_after_a_command_is_the_games();
    test_finish_that_enters_the_chooser_is_the_old_tasks();
    test_resume_drops_a_command_in_flight();
    test_hold_plan();
    test_hold_stands_at_every_decision();
    test_hold_keeps_awake_from_the_start();
    test_hold_takes_commands_without_suspending();
    test_skip_worker_hold_runs_no_worker();
    test_get_up_hold_finishes_sleep_the_games_way();
    test_get_up_hold_leaves_other_states_alone();
    test_no_roam_hold_stands_instead_of_the_games_own_roam();
    test_no_roam_hold_stands_where_a_walk_dropped_its_target();
    test_no_roam_preserves_targets_the_game_does_not_consider_zero();
    test_keep_home_puts_the_home_back_in_the_same_update();
    test_keep_home_precedes_the_fsm_when_the_interrupt_pass_returns_early();
    test_keep_home_takes_a_reset_and_a_mods_home();
    test_keep_home_off_without_the_flag_the_layout_or_the_record();
    test_keep_home_tail_lets_the_game_decide_and_ends_when_left_alone();
    test_passive_keep_home_hold_decides_nothing();
    test_keep_home_threads();
    test_travel_walks_the_games_way();
    test_travel_stands_when_there_and_refuses_without_a_place();
    test_travel_steers_at_the_interrupt_pass();
    test_travel_work_and_arrival_go_on_through_idle_cycles();
    test_counter_log();
    test_threads();
    test_state();
    test_rest_worker();
    std::printf("kiln.routines: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}

// -------------------------------------------------------------------------------------------------- state ----
namespace {

void done(const KilnRoutineResult*, void*) {}

bool has(const std::string& text, const char* part) { return text.find(part) != std::string::npos; }

struct Service {
    World world;
    Book book{world.engine};
    std::map<uint32_t, uintptr_t> where;
    std::map<uint32_t, uintptr_t> saved;  // since 0.2.0-dev.32.3: each villager's ActiveNpcStateSaved
    std::map<uint32_t, Fix> fixes;        // since 1.0: where the server has each villager (none: not readable)
    bool locating = true;                 // false: no locator (travel judged by nothing)
    uint64_t step = 0;
    std::vector<Completion> completions;
    std::vector<std::string> events;

    uint64_t assign(KilnOwner owner, uint32_t npc, const std::string& text, KilnResult want = KILN_OK, const char* says = nullptr) {
        uint64_t ticket = 77;
        std::string problem;
        const KilnResult rc = book.assign(owner, npc, text, &done, nullptr, &ticket, &problem);
        CHECK_EQ(rc, want);
        if (want != KILN_OK) CHECK_EQ(ticket, 0u);
        if (says && !has(problem, says)) {
            ++g_fail;
            std::printf("FAIL assign says \"%s\", wanted \"%s\"\n", problem.c_str(), says);
        }
        return ticket;
    }
    void pre(std::function<void()> host = {}) {
        const Resolver at_saved = [this](uint32_t npc) {
            auto it = saved.find(npc);
            return it == saved.end() ? uintptr_t{0} : it->second;
        };
        const Locator locate = [this](uint32_t npc, Fix& out) {
            auto it = fixes.find(npc);
            if (it == fixes.end()) return false;
            out = it->second;
            return true;
        };
        const Resolver find = [this](uint32_t npc) {
            auto it = where.find(npc);
            return it == where.end() ? uintptr_t{0} : it->second;
        };
        book.commit(find, &at_saved, locating ? &locate : nullptr);
        if (host) host();
        book.publish(++step, locating ? &locate : nullptr);
    }
    void post(const std::vector<Command>& sent = {}) {
        book.post(sent);
        for (auto& c : book.take_completions()) completions.push_back(std::move(c));
        for (auto& e : book.take_events()) events.push_back(std::move(e));
    }
    void tick() {
        pre();
        post();
    }
    std::string inspect(uint32_t npc) {
        std::string json;
        return book.inspect(npc, json) ? json : std::string();
    }
};

bool is(const Completion& c, uint64_t ticket, bool ok, uint32_t code, const char* reason, uint32_t npc, uint64_t revision) {
    return c.ticket == ticket && c.ok == ok && c.code == code && c.reason == reason && c.npc_id == npc && c.revision == revision && c.done == &done;
}

void test_one_completion_per_change() {
    Service s;
    const std::string day = wire("a:day", Kind::Idle, {all_day(Kind::Sit)});
    const uint64_t t = s.assign(1, 7, day);
    CHECK_EQ(t, 1u);
    CHECK(s.inspect(7).empty());  // queued, not committed
    CHECK_EQ(s.book.queued(), 1u);
    s.pre();
    // committed; the villager is not in the world: still ok, PendingSpawn
    CHECK(has(s.inspect(7), "\"assignment\":\"PendingSpawn\"") && has(s.inspect(7), "\"owner\":\"a\"") && has(s.inspect(7), "\"revision\":1"));
    s.post();
    CHECK_EQ(s.completions.size(), 1u);
    CHECK(is(s.completions[0], t, true, KILN_ROUTINE_OK, "", 7, 1));
    CHECK_EQ(s.events.size(), 1u);
    CHECK(has(s.events[0], "{\"type\":\"assignment\",\"before\":null,\"after\":{\"npcId\":7,\"owner\":\"a\",\"key\":\"a:day\",\"planVersion\":1,\"revision\":1,"
                           "\"assignment\":\"PendingSpawn\",\"windowIndex\":-1,\"invocation\":0,\"task\":null,\"taskState\":\"None\",\"nativeState\":0,"
                           "\"lastReason\":null,\"paused\":false},\"reason\":\"Assigned\",\"teardown\":false}"));
    s.tick();
    s.tick();
    CHECK_EQ(s.completions.size(), 1u);  // never a second time
    CHECK_EQ(s.events.size(), 1u);

    // a paused villager: the assignment completes ok, the pause shows in its snapshot
    Villager v(8);
    s.where[8] = v.dynamic();
    const uint64_t t2 = s.assign(1, 8, day);
    s.pre();
    s.world.update(v, native::PhasePause);
    s.post();
    CHECK(is(s.completions[1], t2, true, KILN_ROUTINE_OK, "", 8, 2));
    CHECK(has(s.inspect(8), "\"assignment\":\"Assigned\"") && has(s.inspect(8), "\"paused\":true") && has(s.inspect(8), "\"taskState\":\"None\""));
    CHECK_EQ(s.events.size(), 2u);

    // the task runs and the game fails it: task events only, no completion
    s.pre();
    s.world.update(v, native::PhaseResume);
    s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 1); });
    s.post();
    CHECK_EQ(s.completions.size(), 2u);
    CHECK_EQ(s.events.size(), 5u);
    CHECK(s.events[2] == "{\"type\":\"task\",\"npcId\":8,\"key\":\"a:day\",\"planVersion\":1,\"revision\":2,\"invocation\":1,\"windowIndex\":0,"
                         "\"task\":\"sit\",\"from\":\"None\",\"to\":\"Chosen\",\"reason\":null,\"teardown\":false}");
    CHECK(has(s.events[3], "\"from\":\"Chosen\",\"to\":\"Started\""));
    CHECK(has(s.events[4], "\"from\":\"Started\",\"to\":\"Refused\",\"reason\":\"TaskFailed\""));
    CHECK(has(s.inspect(8), "\"taskState\":\"Refused\"") && has(s.inspect(8), "\"lastReason\":\"TaskFailed\"") &&
          has(s.inspect(8), "\"nativeState\":17") && has(s.inspect(8), "\"task\":\"sit\"") && has(s.inspect(8), "\"paused\":false"));
    // the villager leaves the world: pending again, without an event or a revision
    s.where.erase(8);
    s.tick();
    CHECK(has(s.inspect(8), "\"assignment\":\"PendingSpawn\"") && has(s.inspect(8), "\"revision\":2") && has(s.inspect(8), "\"nativeState\":0"));
    CHECK_EQ(s.events.size(), 5u);
}

void test_already_in_effect_and_owners() {
    Service s;
    uint64_t t = 0;
    // nothing assigned: remove is ok with no revision and no event; resume is a refusal
    CHECK_EQ(s.book.remove(1, 7, &done, nullptr, &t), KILN_OK);
    uint64_t t2 = 0;
    CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t2), KILN_OK);
    s.tick();
    CHECK(is(s.completions[0], t, true, KILN_ROUTINE_OK, "", 7, 0));
    CHECK(is(s.completions[1], t2, false, KILN_ROUTINE_NOT_ASSIGNED, "NotAssigned", 7, 0));
    CHECK(s.events.empty() && s.book.revision() == 0);
    // assigned and not suspended: resume is ok, the old revision, no event
    s.assign(1, 7, wire("a:day", Kind::Idle));
    s.tick();
    CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t), KILN_OK);
    s.tick();
    CHECK(is(s.completions[3], t, true, KILN_ROUTINE_OK, "", 7, 1));
    CHECK(s.events.size() == 1 && s.book.revision() == 1);

    // another mod: assign, remove and resume are refused with the owner's name; nothing is written
    const uint64_t a = s.assign(2, 7, wire("b:day", Kind::Roam));
    uint64_t r = 0, u = 0;
    CHECK_EQ(s.book.remove(2, 7, &done, nullptr, &r), KILN_OK);
    CHECK_EQ(s.book.resume(2, 7, &done, nullptr, &u), KILN_OK);
    s.tick();
    CHECK(is(s.completions[4], a, false, KILN_ROUTINE_OWNED_BY, "OwnedBy:a", 7, 1));
    CHECK(is(s.completions[5], r, false, KILN_ROUTINE_OWNED_BY, "OwnedBy:a", 7, 1));
    CHECK(is(s.completions[6], u, false, KILN_ROUTINE_OWNED_BY, "OwnedBy:a", 7, 1));
    CHECK(s.events.size() == 1 && s.book.revision() == 1 && has(s.inspect(7), "\"key\":\"a:day\""));

    // the owner replaces its plan, then removes it; the villager is free for the other mod in the same step
    const uint64_t rep = s.assign(1, 7, wire("a:night", Kind::Roam, {}, 3));
    s.tick();
    CHECK(is(s.completions[7], rep, true, KILN_ROUTINE_OK, "", 7, 2));
    CHECK(has(s.events[1], "\"reason\":\"Replaced\"") && has(s.events[1], "\"before\":{\"npcId\":7,\"owner\":\"a\",\"key\":\"a:day\"") &&
          has(s.events[1], "\"after\":{\"npcId\":7,\"owner\":\"a\",\"key\":\"a:night\",\"planVersion\":3,\"revision\":2"));
    CHECK_EQ(s.book.remove(1, 7, &done, nullptr, &r), KILN_OK);
    const uint64_t next = s.assign(2, 7, wire("b:day", Kind::Roam));
    s.tick();
    CHECK(is(s.completions[8], r, true, KILN_ROUTINE_OK, "", 7, 3));
    CHECK(is(s.completions[9], next, true, KILN_ROUTINE_OK, "", 7, 4));
    CHECK(has(s.events[2], "\"assignment\":\"Removed\"") && has(s.events[2], "\"reason\":\"Removed\"") && has(s.events[2], "\"revision\":3"));
    CHECK(has(s.events[3], "\"before\":null") && has(s.events[3], "\"owner\":\"b\""));
    // an earlier success stays a success when a later change of the same step removes it
    const uint64_t x = s.assign(1, 9, wire("a:day", Kind::Idle));
    CHECK_EQ(s.book.remove(1, 9, &done, nullptr, &r), KILN_OK);
    s.tick();
    CHECK(is(s.completions[10], x, true, KILN_ROUTINE_OK, "", 9, 5));
    CHECK(is(s.completions[11], r, true, KILN_ROUTINE_OK, "", 9, 6));
    CHECK(s.inspect(9).empty());
}

void test_bad_arguments_and_the_owners_mod() {
    Service s;
    const std::string day = wire("a:day", Kind::Idle);
    uint64_t t = 5;
    CHECK_EQ(s.book.assign(0, 7, day, &done, nullptr, &t), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.assign(1, 0, day, &done, nullptr, &t), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.assign(1, 7, day, nullptr, nullptr, &t), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.assign(1, 7, day, &done, nullptr, nullptr), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.remove(1, 7, nullptr, nullptr, &t), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.resume(0, 7, &done, nullptr, &t), KILN_ERR_INVALID_ARGUMENT);
    s.assign(1, 7, replaced(day, "\"format\":1", "\"format\":3"), KILN_ERR_INVALID_ARGUMENT, "format 3");
    CHECK_EQ(s.book.queued(), 0u);
    // a refused plan binds nothing: the owner can still become another mod's
    s.assign(1, 7, wire("b:day", Kind::Idle));
    // bound: this owner's plans are b's, and b's plans are this owner's
    s.assign(1, 8, day, KILN_ERR_INVALID_ARGUMENT, "not a plan of b");
    s.assign(2, 8, wire("b:night", Kind::Idle), KILN_ERR_INVALID_ARGUMENT, "another owner");
    s.assign(2, 8, wire("bb:night", Kind::Idle));  // a mod whose id only starts like b's is its own
    s.tick();
    CHECK_EQ(s.completions.size(), 2u);
    CHECK(s.events.size() == 2);
}

void test_queue_limit() {
    Service s;
    const std::string day = wire("a:day", Kind::Idle);
    for (uint32_t i = 1; i <= KILN_ROUTINES_MAX_QUEUED; ++i) s.assign(1, i, day);
    CHECK_EQ(s.book.queued(), 256u);
    s.assign(1, 1000, day, KILN_ERR_BUFFER_TOO_SMALL);
    uint64_t t = 9;
    CHECK_EQ(s.book.remove(1, 1, &done, nullptr, &t), KILN_ERR_BUFFER_TOO_SMALL);
    CHECK_EQ(t, 0u);
    s.tick();
    CHECK_EQ(s.completions.size(), 256u);  // every admitted change completed; the refused ones never do
    CHECK_EQ(s.events.size(), 256u);       // and no event was dropped
    bool all = true;
    for (size_t i = 0; i < s.completions.size(); ++i) all = all && s.completions[i].ok && s.completions[i].revision == i + 1;
    CHECK(all);
    CHECK(s.inspect(1000).empty());
    s.assign(1, 1000, day);  // free again after the step
    s.tick();
    CHECK(!s.inspect(1000).empty());
}

void test_revoke() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    s.assign(2, 8, wire("b:day", Kind::Idle));
    Villager v(7);
    s.where[7] = v.dynamic();
    s.pre();
    s.world.update(v);  // a task is running when the owner goes
    s.post();
    const size_t events = s.events.size();
    const uint64_t queued = s.assign(1, 9, wire("a:day", Kind::Idle));
    const uint64_t others = s.assign(2, 10, wire("b:day", Kind::Idle));
    std::thread([&] { s.book.revoke_owner(1); }).join();  // any thread
    CHECK(!s.inspect(7).empty());                          // until the next Pre
    // the mod's next owner (a reload) can queue at once, also for the villager the old owner still holds
    const uint64_t again = s.assign(3, 7, wire("a:day", Kind::Roam));
    s.tick();
    // the revoked owner's queued change is dropped: nothing calls a revoked owner
    CHECK_EQ(s.completions.size(), 4u);
    CHECK(std::none_of(s.completions.begin(), s.completions.end(), [&](const Completion& c) { return c.ticket == queued; }));
    CHECK(is(s.completions[2], others, true, KILN_ROUTINE_OK, "", 10, 4));
    CHECK(is(s.completions[3], again, true, KILN_ROUTINE_OK, "", 7, 5));
    CHECK(s.inspect(9).empty());
    CHECK(has(s.events[events], "\"type\":\"task\"") && has(s.events[events], "\"to\":\"Suspended\",\"reason\":\"Removed\""));
    CHECK(has(s.events[events + 1], "\"assignment\":\"Removed\"") && has(s.events[events + 1], "\"reason\":\"OwnerUnloaded\"") &&
          has(s.events[events + 1], "\"revision\":3"));
    CHECK(has(s.inspect(7), "\"revision\":5") && has(s.inspect(7), "\"taskState\":\"None\""));
    CHECK(!s.inspect(8).empty());
    // the old owner's villager is no longer chosen for by the old plan
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    CHECK(v.state() == native::Roam);
    s.post();
}

void test_world_stop() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    s.assign(1, 8, wire("a:day", Kind::Idle));
    Villager v(7);
    s.where[7] = v.dynamic();
    s.pre();
    s.world.update(v);
    s.post();
    const size_t events = s.events.size();
    const uint64_t queued = s.assign(1, 9, wire("a:day", Kind::Idle));
    s.book.stop();
    s.post();
    CHECK(is(s.completions.back(), queued, false, KILN_ROUTINE_WORLD_STOPPED, "WorldStopped", 9, 0));
    CHECK_EQ(s.events.size(), events + 3);
    CHECK(has(s.events[events], "\"type\":\"task\",\"npcId\":7") && has(s.events[events], "\"from\":\"Started\",\"to\":\"Suspended\",\"reason\":\"WorldStopped\",\"teardown\":true"));
    CHECK(has(s.events[events + 1], "\"before\":{\"npcId\":7") && has(s.events[events + 1], "\"assignment\":\"Assigned\"") &&
          has(s.events[events + 1], "\"assignment\":\"PendingSpawn\"") && has(s.events[events + 1], "\"reason\":\"WorldStopped\",\"teardown\":true") &&
          has(s.events[events + 1], "\"taskState\":\"Suspended\""));
    CHECK(has(s.events[events + 2], "\"after\":{\"npcId\":8") && has(s.events[events + 2], "\"teardown\":true"));
    // nothing of the world is kept: no assignment, no owned villager, revisions from 1 in the next world
    CHECK(s.inspect(7).empty() && s.book.assigned() == 0 && s.world.engine.empty());
    v.state() = native::DecideTask;
    s.world.update(v);
    CHECK_EQ(v.vanilla, 1);
    const size_t n = s.completions.size();
    s.book.stop();
    s.tick();
    CHECK_EQ(s.completions.size(), n);
    s.assign(1, 7, wire("a:day", Kind::Idle));
    s.tick();
    CHECK(s.completions.back().ok && s.completions.back().revision == 1);
}

void test_replace_closes_the_running_task() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    Villager v(7);
    s.where[7] = v.dynamic();
    s.pre();
    s.world.update(v);
    s.post();
    const size_t events = s.events.size();
    s.assign(1, 7, wire("a:night", Kind::Idle));
    s.tick();
    CHECK(has(s.events[events], "\"key\":\"a:day\"") && has(s.events[events], "\"to\":\"Suspended\",\"reason\":\"Replaced\""));
    CHECK(has(s.events[events + 1], "\"reason\":\"Replaced\""));
    CHECK(has(s.inspect(7), "\"task\":null") && has(s.inspect(7), "\"windowIndex\":-1"));
    // the hooks run the new plan from this step on
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.state() == native::Idle && has(s.events.back(), "\"key\":\"a:night\""));
}


void test_manual_suspension_in_the_book() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    Villager v(7);
    s.where[7] = v.dynamic();
    s.pre();
    s.world.update(v);
    s.post();
    const size_t events = s.events.size();
    v.command_state = 1;
    s.pre();
    s.world.run(v, [](Villager& x) { entry_commands(x.ctx); });
    s.post();
    // the assignment first, at a new revision; then the task the command ended
    CHECK_EQ(s.events.size(), events + 2);
    CHECK(has(s.events[events], "\"type\":\"assignment\"") && has(s.events[events], "\"reason\":\"ManualSuspended\"") &&
          has(s.events[events], "\"after\":{\"npcId\":7") && has(s.events[events], "\"assignment\":\"ManualSuspended\"") &&
          has(s.events[events], "\"revision\":2"));
    CHECK(has(s.events[events + 1], "\"to\":\"Suspended\",\"reason\":\"ManualSuspended\""));
    CHECK(has(s.inspect(7), "\"assignment\":\"ManualSuspended\"") && has(s.inspect(7), "\"lastReason\":\"ManualCommand\""));
    // later commands while suspended: no new revision, no event
    s.pre();
    s.world.run(v, [](Villager& x) { entry_commands(x.ctx); });
    s.post();
    CHECK_EQ(s.events.size(), events + 2);
    CHECK_EQ(s.book.revision(), 2u);
    // the game decides while suspended
    v.command_state = 0;
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK_EQ(v.vanilla, 1);
    // the owner resumes: the plan decides at the next decision
    uint64_t t = 0;
    CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t), KILN_OK);
    s.tick();
    CHECK(has(s.events.back(), "\"reason\":\"Resumed\"") && has(s.inspect(7), "\"assignment\":\"Assigned\""));
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.state() == native::Roam && v.vanilla == 1);
}


void test_claims() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle));
    s.tick();
    // Kiln.Blocks names owner 2 for mod a (the code owner of a mod whose routine a restart bound under owner 1)
    s.book.claim(2, "a");
    uint64_t t = 0;
    CHECK_EQ(s.book.remove(2, 7, &done, nullptr, &t), KILN_OK);
    s.tick();
    CHECK(is(s.completions.back(), t, true, KILN_ROUTINE_OK, "", 7, 2));  // the routine moved to the claimed owner
    // the old owner and an owner nobody claimed cannot take a's plans; a claimed owner cannot assign another mod's
    s.assign(1, 8, wire("a:day", Kind::Idle), KILN_ERR_INVALID_ARGUMENT, "another owner");
    s.assign(3, 8, wire("a:day", Kind::Idle), KILN_ERR_INVALID_ARGUMENT, "another owner");
    s.assign(2, 8, wire("b:day", Kind::Idle), KILN_ERR_INVALID_ARGUMENT, "not a plan of a");
    // an owner a plan bound before Kiln named it (a plugin claiming b's key) loses that binding to the claim
    s.assign(4, 9, wire("b:day", Kind::Idle));
    s.tick();
    s.book.claim(5, "b");
    s.assign(4, 10, wire("b:night", Kind::Idle), KILN_ERR_INVALID_ARGUMENT, "another owner");
    CHECK_EQ(s.book.remove(5, 9, &done, nullptr, &t), KILN_OK);
    s.tick();
    CHECK(s.completions.back().ok && s.inspect(9).empty());
}

void test_no_call_after_a_revoke() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle));
    s.pre();
    s.book.revoke_owner(1);  // between the commit and the Post
    s.post();
    CHECK(s.completions.empty());
    s.tick();
    CHECK(s.completions.empty());
}

void test_resume_starts_afresh() {
    Service s;
    s.assign(1, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    Villager v(7);
    s.where[7] = v.dynamic();
    s.pre();
    s.world.update(v);
    s.post();
    v.command_state = 1;
    s.pre();
    s.world.run(v, [](Villager& x) { entry_commands(x.ctx); });
    s.post();
    uint64_t t = 0;
    CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t), KILN_OK);
    s.tick();
    CHECK(has(s.inspect(7), "\"assignment\":\"Assigned\"") && has(s.inspect(7), "\"task\":null") && has(s.inspect(7), "\"windowIndex\":-1"));
}

void test_restore() {
    Service s;
    const std::string day = wire("a:day", Kind::Idle, {all_day(Kind::Roam)});
    uint64_t t = 0;
    std::string problem;
    CHECK_EQ(s.book.restore(1, 7, day, 0, false, "", &done, nullptr, &t, &problem), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.restore(1, 7, wire("b:day", Kind::Idle), 3, false, "", &done, nullptr, &t), KILN_OK);  // binds owner 1 to b
    CHECK_EQ(s.book.restore(1, 8, day, 3, false, "", &done, nullptr, &t, &problem), KILN_ERR_INVALID_ARGUMENT);  // a's plan, b's owner
    Service r;
    // a plain rebind: the saved revision, the saved suspension, no event
    uint64_t t1 = 0, t2 = 0;
    CHECK_EQ(r.book.restore(1, 7, day, 5, true, "", &done, nullptr, &t1), KILN_OK);
    CHECK_EQ(r.book.restore(1, 8, wire("a:day", Kind::Idle, {}, 2), 9, false, "Migrated", &done, nullptr, &t2), KILN_OK);
    r.tick();
    CHECK(is(r.completions[0], t1, true, KILN_ROUTINE_OK, "", 7, 5));
    CHECK(is(r.completions[1], t2, true, KILN_ROUTINE_OK, "", 8, 9));
    CHECK(has(r.inspect(7), "\"revision\":5") && has(r.inspect(7), "\"assignment\":\"ManualSuspended\"") &&
          has(r.inspect(7), "\"lastReason\":\"ManualCommand\""));
    CHECK_EQ(r.events.size(), 1u);  // only the migrated one says so
    CHECK(has(r.events[0], "\"reason\":\"Migrated\"") && has(r.events[0], "\"before\":null") && has(r.events[0], "\"planVersion\":2"));
    // the counter goes on above the restored revisions and the floor
    r.book.set_revision_floor(20);
    r.book.set_revision_floor(4);  // never down
    uint64_t t3 = 0;
    CHECK_EQ(r.book.resume(1, 7, &done, nullptr, &t3), KILN_OK);
    r.tick();
    CHECK(is(r.completions[2], t3, true, KILN_ROUTINE_OK, "", 7, 21));
    // a villager that already has a routine keeps it (the owner assigned before world-ready): ok, nothing changes
    uint64_t t4 = 0;
    CHECK_EQ(r.book.restore(1, 7, wire("a:day", Kind::Idle), 2, false, "", &done, nullptr, &t4), KILN_OK);
    r.tick();
    CHECK(is(r.completions[3], t4, true, KILN_ROUTINE_OK, "", 7, 21));
    CHECK(has(r.inspect(7), "\"key\":\"a:day\"") && has(r.inspect(7), "\"revision\":21"));
    // and the hooks run the restored plan
    Villager v(8);
    r.where[8] = v.dynamic();
    r.pre();
    r.world.update(v);
    r.post();
    CHECK(v.state() == native::Idle && v.vanilla == 0);
}
}  // namespace


void test_holds_in_the_book() {
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    // bad arguments
    CHECK_EQ(s.book.hold(0, 7, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.hold(1, 0, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.hold(1, 7, 0x80000000u), KILN_ERR_INVALID_ARGUMENT);  // a flag that is not defined
    CHECK_EQ(s.book.release(1, 7), KILN_ERR_NOT_FOUND);
    CHECK(!s.book.held(7));
    // a hold: the villager stands from the next Pre, and no event or completion comes of it
    CHECK_EQ(s.book.hold(1, 7, 0), KILN_OK);
    CHECK(s.book.held(7) && s.book.holding() == 1);
    CHECK_EQ(s.book.hold(1, 7, 0), KILN_OK);  // again: still one
    CHECK_EQ(s.book.holding(), 1u);
    v.vanilla_checks_sleep = true;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.state() == native::Idle && v.vanilla == 0 && s.events.empty() && s.completions.empty());
    // released: the game decides again from the next Pre
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    CHECK(!s.book.held(7));
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK_EQ(v.vanilla, 1);
}

void test_a_hold_suspends_a_routine() {
    // a hold is a manual command (Follow, GoTo with a hold): a routine on the villager is suspended as by one, and stays
    // so after the hold until its owner's resume
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    s.assign(2, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    s.tick();
    const size_t before = s.events.size();
    CHECK_EQ(s.book.hold(1, 7, 0), KILN_OK);
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.state() == native::Idle);  // the hold's, not the plan's Roam
    CHECK_EQ(s.events.size(), before + 1);
    CHECK(has(s.events.back(), "\"reason\":\"ManualSuspended\"") && has(s.inspect(7), "\"assignment\":\"ManualSuspended\"") &&
          has(s.inspect(7), "\"lastReason\":\"ManualCommand\""));
    // held for more steps: no second suspension
    s.tick();
    CHECK_EQ(s.events.size(), before + 1);
    s.book.release(1, 7);
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK_EQ(v.vanilla, 1);  // suspended: the game decides
}

void test_holds_go_with_their_owner_and_the_world() {
    Service s;
    Villager v(7), u(8);
    s.where[7] = v.dynamic();
    s.where[8] = u.dynamic();
    s.book.hold(1, 7, 0);
    s.book.hold(3, 8, 0);
    s.tick();
    s.book.revoke_owner(1);
    s.tick();
    CHECK(!s.book.held(7) && s.book.held(8));
    s.book.stop();
    CHECK(!s.book.held(8) && s.book.holding() == 0);
}

void test_hold_limit() {
    Service s;
    for (uint32_t i = 1; i <= KILN_ROUTINES_MAX_HOLDS; ++i) CHECK_EQ(s.book.hold(1, i, 0), KILN_OK);
    CHECK_EQ(s.book.hold(1, KILN_ROUTINES_MAX_HOLDS + 1, 0), KILN_ERR_BUFFER_TOO_SMALL);
    CHECK_EQ(s.book.hold(1, 1, 0), KILN_OK);  // one already held is no new one
}

void test_skip_worker_holds_in_the_book() {
    // since 0.2.0-dev.31.33: KILN_ROUTINES_HOLD_SKIP_WORKER, and holding a held villager again sets its flags (a fight
    // ends while a Follow's hold stays: the worker runs again, the villager still stands at his decisions)
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    CHECK_EQ(kHoldFlags, KILN_ROUTINES_HOLD_SKIP_WORKER | KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM |
                             KILN_ROUTINES_HOLD_KEEP_HOME | KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_REST_WORKER);
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_SKIP_WORKER | 0x80000000u), KILN_ERR_INVALID_ARGUMENT);
    CHECK(!s.book.held(7));
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_SKIP_WORKER), KILN_OK);
    CHECK_EQ(s.book.hold_flags(7), KILN_ROUTINES_HOLD_SKIP_WORKER);
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.threads.empty() && v.state() == native::DecideTask);
    CHECK_EQ(s.world.engine.stats.skipped_workers.load(), 1u);
    // held again without the flag: from the next Pre the worker runs, and the hold's plan decides
    CHECK_EQ(s.book.hold(1, 7, 0), KILN_OK);
    CHECK_EQ(s.book.hold_flags(7), 0u);
    CHECK_EQ(s.book.holding(), 1u);
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.threads.size() == 1 && v.state() == native::Idle && v.vanilla == 0);
    // and skipped again
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_SKIP_WORKER), KILN_OK);
    s.pre();
    s.world.update(v);
    s.post();
    CHECK_EQ(v.threads.size(), 1u);
    CHECK_EQ(s.world.engine.stats.skipped_workers.load(), 2u);
    // released: the game's worker and the game's choice
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    CHECK_EQ(s.book.hold_flags(7), 0u);
    v.state() = native::DecideTask;
    s.pre();
    s.world.update(v);
    s.post();
    CHECK(v.threads.size() == 2 && v.vanilla == 1);
}

void test_get_up_holds_in_the_book() {
    // since 0.2.0-dev.32.3: KILN_ROUTINES_HOLD_GET_UP reaches the hooks from the next Pre, and holding again without it
    // takes it away
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_GET_UP), KILN_OK);
    CHECK_EQ(s.book.hold_flags(7), KILN_ROUTINES_HOLD_GET_UP);
    s.pre();
    v.state() = native::Sleep;
    s.world.run(v, &interrupt_pass);
    s.post();
    CHECK(v.state() == native::FinishTask);
    CHECK_EQ(s.book.hold(1, 7, 0), KILN_OK);
    s.pre();
    v.state() = native::Sleep;
    s.world.run(v, &interrupt_pass);
    s.post();
    CHECK(v.state() == native::Sleep);
    CHECK_EQ(s.world.engine.stats.got_up.load(), 1u);
}

void test_no_roam_holds_in_the_book() {
    // since 0.2.0-dev.32.3: KILN_ROUTINES_HOLD_NO_ROAM reaches the hooks from the next Pre
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_NO_ROAM | KILN_ROUTINES_HOLD_GET_UP), KILN_OK);
    s.pre();
    v.state() = native::Roam;
    s.world.run(v, &interrupt_pass);  // no point: the game's roam would pick one around home
    s.post();
    CHECK(v.state() == native::Idle);
    CHECK_EQ(s.world.engine.stats.roams_stood.load(), 1u);
}

void test_keep_home_holds_in_the_book() {
    // since 0.2.0-dev.32.3: KILN_ROUTINES_HOLD_KEEP_HOME keeps the home from the next Pre; a release leaves a tail (the
    // game decides, his home is kept) that ends at the first update with a player near the game leaves the home alone
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    s.saved[7] = v.saved_address();
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_KEEP_HOME), KILN_OK);
    s.pre();
    s.world.run(v, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    s.post();
    CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    CHECK(s.book.tailing(7) && s.book.holding() == 0);
    for (int i = 0; i < 3; ++i) {  // the rule still fires: the tail keeps the home, the game decides
        s.pre();
        s.world.run(v, [](Villager& y) {
            adopt(y);
            interrupt_pass(y);
        });
        s.post();
        CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));
        CHECK(s.book.tailing(7));
    }
    s.pre();
    v.state() = native::DecideTask;
    s.world.update(v);
    CHECK(v.vanilla == 1);  // the game's chooser in the tail
    v.base_adopts = false;
    s.world.run(v, [](Villager& x) { adopt(x); interrupt_pass(x); });  // taken home: the rule leaves him alone
    v.base_adopts = true;
    s.post();
    CHECK(!s.book.tailing(7));
    s.pre();
    s.world.run(v, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    s.post();
    CHECK(v.home_is(5071.25f, 863.0f, 4767.25f));  // no hold, no tail: the game's
    // a release without KEEP_HOME leaves none; a new hold takes a tail's place; a world stop ends tails
    CHECK_EQ(s.book.hold(1, 7, 0), KILN_OK);
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    CHECK(!s.book.tailing(7));
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_KEEP_HOME), KILN_OK);
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    CHECK(s.book.tailing(7));
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_KEEP_HOME | KILN_ROUTINES_HOLD_GET_UP), KILN_OK);
    CHECK(!s.book.tailing(7) && s.book.holding() == 1);
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    s.book.stop();
    CHECK_EQ(s.book.tails(), 0u);
}

void test_keep_home_flags_in_the_book() {
    // PASSIVE takes KEEP_HOME only; a build whose routines.keep_home is off takes neither (a changed build: only these
    // flags go); a passive hold suspends no routine
    Service s;
    Villager v(7);
    s.where[7] = v.dynamic();
    s.saved[7] = v.saved_address();
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_PASSIVE), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME | KILN_ROUTINES_HOLD_GET_UP), KILN_ERR_INVALID_ARGUMENT);
    s.assign(1, 7, wire("t:idle", Kind::Idle, {all_day(Kind::Idle)}));
    s.tick();
    CHECK_EQ(s.book.hold(1, 7, KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME), KILN_OK);
    s.tick();
    CHECK(s.inspect(7).find("\"assignment\":\"Assigned\"") != std::string::npos);  // not suspended
    v.trackers(true);
    v.set_home(3229.0f, 834.5f, 2062.4f);
    s.pre();
    s.world.run(v, [](Villager& y) {
        adopt(y);
        interrupt_pass(y);
    });
    s.post();
    CHECK(v.home_is(3229.0f, 834.5f, 2062.4f));  // kept on the routine's slot
    CHECK_EQ(s.book.release(1, 7), KILN_OK);
    // routines.keep_home off
    Service off;
    off.book.set_hold_flags(kHoldFlags & ~kKeepHomeFlags);
    CHECK_EQ(off.book.hold_flags_taken(), KILN_ROUTINES_HOLD_SKIP_WORKER | KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM | KILN_ROUTINES_HOLD_REST_WORKER);
    CHECK_EQ(off.book.hold(1, 7, KILN_ROUTINES_HOLD_KEEP_HOME), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(off.book.hold(1, 7, KILN_ROUTINES_HOLD_GET_UP), KILN_OK);
}

// ------------------------------------------------------------ since 1.0: KILN_ROUTINES_HOLD_REST_WORKER ----

constexpr uint32_t kRest = KILN_ROUTINES_HOLD_REST_WORKER, kSkip = KILN_ROUTINES_HOLD_SKIP_WORKER;

// The update's command list as the game keeps it: blocks of 0x800 bytes, the next one's number (from 1; 0: none) at +2, the
// 72-byte events from +8 with the NpcId at +12.
struct CommandList {
    alignas(8) uint8_t list[0x48] = {};
    std::vector<uint8_t> blocks;
    uint32_t count = 0;

    void put() {
        const uint8_t* base = blocks.data();
        std::memcpy(list + 0x30, &base, sizeof base);
        std::memcpy(list + 0x18, &count, sizeof count);
        const uint16_t first = blocks.empty() ? 0 : 1;
        std::memcpy(list + 0x40, &first, sizeof first);
    }
    void clear() { blocks.clear(), count = 0, put(); }
    void add(uint32_t npc, uint32_t type = 1, float x = 0) {  // since 1.0: type 0 a Reset, 1 a GoTo, to (x, 1, 1)
        const uint32_t in_block = count % 28;  // (0x800 - 8) / 72
        if (!in_block) {
            const uint16_t number = static_cast<uint16_t>(blocks.size() / 0x800 + 1);
            if (number > 1) std::memcpy(blocks.data() + (number - 2) * 0x800 + 2, &number, sizeof number);
            blocks.resize(blocks.size() + 0x800);
        }
        uint8_t* event = blocks.data() + blocks.size() - 0x800 + 8 + in_block * 72;
        const float at[3] = {x, 1, 1};
        std::memcpy(event + 8, &type, sizeof type);
        std::memcpy(event + 12, &npc, sizeof npc);
        std::memcpy(event + 16, at, sizeof at);
        ++count;
        put();
    }
    // since 1.0: as a program of Kiln's reads them in the same step
    std::vector<Command> events() const {
        std::vector<Command> all(std::min<size_t>(count, blocks.size() / 0x800 * 28));  // a test's odd count reads nothing
        for (size_t i = 0; i < all.size(); ++i) std::memcpy(all[i].data(), blocks.data() + i / 28 * 0x800 + 8 + i % 28 * 72, 72);
        return all;
    }
};

// A villager in the book whose worker runs as the game's does: the commands, then the interrupt pass, then the state.
struct Rester {
    Service s;
    Villager v{7};
    CommandList commands;
    // since 1.0: he has his SteeringAgent. The game's worker is a program over the villagers who have one: who drives him takes
    // it, and then the game does not call the worker for him, rested or not (npc_active_behavior's write list)
    bool steering = true;
    uint64_t body = 1;
    int looks = 0;

    Rester() {
        s.book.set_looker([this](uint32_t npc, Stance& out) {
            ++looks;
            if (npc != 7 || !s.where.count(7)) return false;
            out = Stance{body, steering, v.state() == native::Idle, (v.common[0] & 0x0b) != 0};
            return true;
        });
        s.where[7] = v.dynamic();
        s.saved[7] = v.saved_address();
        commands.clear();
        v.put(0x4d8, commands.list);
        v.state() = native::Idle;
    }
    // what the worker does in an update without a command; the default leaves Idle alone
    std::function<void(Villager&)> game = [](Villager&) {};
    static void whole_worker(Villager& x) {
        entry_commands(x.ctx);
        interrupt_pass(x);
        dispatch(x, native::PhaseUpdate);
    }
    void send(uint8_t state) { v.command_state = state, commands.add(7); }  // 1: a Reset, 7: a GoTo
    void tell(uint32_t type, float x) { commands.add(7, type, x); }  // since 1.0: 0 a Reset, 1 a GoTo, read from the list
    // one step with one update of his; a command lives for one step. True: his worker ran
    bool step() {
        const size_t ran = v.threads.size();
        s.pre();
        if (steering) s.world.run(v, &whole_worker);
        s.post(commands.events());
        v.command_state = 0;
        commands.clear();
        return v.threads.size() != ran;
    }
    KilnResult rests() const { return s.book.worker_rests(7); }
    // steps until his worker rests; -1: not within `most`
    int until_rest(int most = 200) {
        for (int i = 0; i < most; ++i)
            if (!step()) return i;
        return -1;
    }
};

void test_rest_worker_rests_only_in_a_quiet_idle() {
    Rester r;
    CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);  // not held
    CHECK_EQ(r.s.book.hold(1, 7, kRest), KILN_OK);
    CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);  // held, but no step has run
    for (int i = 0; i < kRestAfter; ++i) {
        CHECK(r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    }
    r.v.calls.clear();
    for (int i = 0; i < 100; ++i) {
        CHECK(!r.step());
        CHECK_EQ(r.rests(), KILN_OK);
    }
    CHECK(r.v.calls.empty() && r.v.state() == native::Idle && r.v.vanilla == 0 && r.s.events.empty());  // nothing of it ran
    CHECK_EQ(r.s.world.engine.stats.rested_workers.load(), 100u);
    CHECK_EQ(r.s.world.engine.stats.skipped_workers.load(), 0u);
    // a step in which his worker did not run though he has all it needs says nothing about him
    r.s.tick();
    CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    CHECK(!r.step());  // and he still is at rest
    // any other state is the worker's to finish, however long it takes
    for (uint8_t state = 0; state < native::StateCount; ++state) {
        if (state == native::Idle || state == native::DecideTask) continue;  // DecideTask: the hold stands him in Idle at once
        r.v.state() = state;
        for (int i = 0; i < 2 * kRestAfter; ++i) CHECK(r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    }
    r.v.state() = native::DecideTask;
    CHECK(r.until_rest() > kRestAfter);
    // a talk wakes him in the same update and keeps him awake: turning 1, greeting 2, playing a conversation 8; a player
    // near him (4) or the forced evening (0x10) does not
    for (uint8_t bit : {1, 2, 8}) {
        r.v.common[0] = bit;
        for (int i = 0; i < 2 * kRestAfter; ++i) CHECK(r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        r.v.common[0] = 0;
        CHECK_EQ(r.until_rest(), int{kRestAfter});
    }
    for (uint8_t bit : {4, 0x10}) {
        r.v.common[0] = bit;
        CHECK(!r.step());
    }
}

void test_rest_worker_takes_a_command_in_the_same_update() {
    Rester r;
    r.v.trackers(true);
    r.v.set_home(1, 2, 3);
    r.s.book.hold(1, 7, kRest | KILN_ROUTINES_HOLD_KEEP_HOME | KILN_ROUTINES_HOLD_NO_ROAM);
    CHECK(r.until_rest() > 0);
    // a GoTo: the whole worker, in the update that has the command
    r.v.calls.clear();
    r.v.target(9, 9, 9);
    r.send(native::Roam);
    CHECK(r.step());
    CHECK(r.v.calls == calls({{'C', native::Roam}, {'S', native::Roam}}) && r.v.state() == native::Roam);
    CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    CHECK(t_answer == 0);  // the interrupt pass ran in it too
    // he walks as long as the walk takes, arrives, and the hold goes on: quiet, then at rest again
    for (int i = 0; i < 300; ++i) CHECK(r.step() && r.v.state() == native::Roam);
    r.v.state() = native::Idle;
    CHECK_EQ(r.until_rest(), int{kRestAfter});
    CHECK_EQ(r.rests(), KILN_OK);
    // a Reset: its home is his home
    r.v.command_home[0] = 50, r.v.command_home[1] = 60, r.v.command_home[2] = 70;
    r.send(native::Start);
    CHECK(r.step());
    CHECK(r.v.state() == native::Start && r.v.home_is(50, 60, 70));
    r.v.state() = native::Idle;  // the game's Start is done
    CHECK_EQ(r.until_rest(), int{kRestAfter});
    // a command that ends in its own update (he stands there already): one rest later he is at rest again, not at once
    r.send(native::Idle);
    CHECK(r.step() && r.v.state() == native::Idle);
    CHECK_EQ(r.until_rest(), int{kRestAfter});
    // one in every step, and one in every twentieth: his worker runs throughout
    for (int i = 0; i < 300; ++i) {
        r.send(native::Idle);
        CHECK(r.step());
    }
    for (int i = 0; i < 300; ++i) {
        if (i % 20 == 0) r.send(native::Idle);
        CHECK(r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    }
    CHECK(r.until_rest() > 0);
    // somebody else's commands do not wake him; his own does, wherever it is in the list
    for (int others : {1, 27, 28, 29, 56, 60}) {
        for (int i = 0; i < others; ++i) r.commands.add(1000 + i);
        CHECK(!r.step());
        for (int i = 0; i < others; ++i) r.commands.add(1000 + i);
        r.send(native::Idle);
        CHECK(r.step());
        CHECK_EQ(r.until_rest(), int{kRestAfter});
    }
}

void test_rest_worker_reads_an_odd_list_as_a_command() {
    Rester r;
    r.s.book.hold(1, 7, kRest);
    CHECK(r.until_rest() > 0);
    const auto odd = [&](auto&& change) {
        change();
        const bool ran = r.step();  // puts the list right again
        r.v.put(0x4d8, r.commands.list);
        CHECK(ran);
        CHECK_EQ(r.until_rest(), int{kRestAfter});
    };
    odd([&] { r.v.put(0x4d8, nullptr); });
    odd([&] { r.commands.count = 1, r.commands.put(); });  // a count without blocks
    odd([&] {
        for (int i = 0; i < 28; ++i) r.commands.add(1000);
        r.commands.count = 29, r.commands.put();  // the chain ends before the count
    });
    odd([&] {
        r.commands.add(1000);
        r.commands.count = commands::kMost + 1, r.commands.put();
    });
    // a build where the list is not found: the flag is not taken, and a hook that got it all the same never rests him
    r.s.world.engine.layout.ctx_commands = 0;
    CHECK_EQ(r.until_rest(), -1);
    Service off;
    off.book.set_hold_flags(kHoldFlags & ~kRestFlags);
    CHECK_EQ(off.book.hold(1, 7, kRest), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(off.book.hold(1, 7, KILN_ROUTINES_HOLD_KEEP_HOME), KILN_OK);
}

void test_rest_worker_is_nothing_to_the_other_holds() {
    // without the flag nothing is different: the same calls in the same order, the command list never looked at
    const auto story = [](uint32_t flags, bool readable) {
        Rester r;
        if (flags != ~0u) r.s.book.hold(1, 7, flags);
        for (int i = 0; i < 120; ++i) {
            if (i % 40 == 10) r.send(native::Roam);
            if (i % 40 == 30) r.v.state() = native::DecideTask;
            if (!readable) r.v.put(0x4d8, reinterpret_cast<void*>(uintptr_t{0x10}));  // a read of it would fault
            r.step();
            CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
            r.v.put(0x4d8, r.commands.list);
        }
        CHECK_EQ(r.s.world.engine.stats.rested_workers.load(), 0u);
        return std::pair(r.v.calls, r.v.threads.size());
    };
    for (uint32_t flags : {~0u, 0u, uint32_t{KILN_ROUTINES_HOLD_KEEP_HOME}, KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME,
                           uint32_t{KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM}, uint32_t{kSkip}}) {
        const auto seen = story(flags, true);
        CHECK(story(flags, false) == seen);
        CHECK_EQ(seen.second, flags == kSkip ? 0u : 120u);
    }
}

void test_rest_worker_beside_other_holds() {
    // SKIP_WORKER wins while it is set, in either order, and whichever goes first
    for (bool skip_first : {false, true}) {
        Rester r;
        r.s.book.hold(1, 7, skip_first ? kSkip : kRest);
        if (!skip_first) CHECK(r.until_rest() > 0);
        CHECK_EQ(r.s.book.hold(1, 7, kSkip | kRest), KILN_OK);
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);  // at once, before the next step
        r.send(native::Roam);
        for (int i = 0; i < 60; ++i) {
            CHECK(!r.step());
            CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        }
        CHECK(r.v.state() == native::Idle);  // the command was never his
        CHECK_EQ(r.s.book.hold(1, 7, kRest), KILN_OK);  // the fight is over: awake first, then at rest
        CHECK_EQ(r.until_rest(), int{kRestAfter});
        CHECK_EQ(r.rests(), KILN_OK);
        // the rest goes first, the fight stays
        r.s.book.hold(1, 7, kSkip | kRest);
        r.step();
        r.s.book.hold(1, 7, kSkip);
        CHECK(!r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        CHECK_EQ(r.s.book.release(1, 7), KILN_OK);
        CHECK(r.step() && r.step());
    }
    // a Follow, HoldAt or Stay takes the one hold over, and the brain's comes back after it
    for (uint32_t other : {KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM | KILN_ROUTINES_HOLD_KEEP_HOME, uint32_t{KILN_ROUTINES_HOLD_KEEP_HOME},
                           KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME}) {
        Rester r;
        r.s.book.hold(1, 7, kRest);
        CHECK(r.until_rest() > 0);
        r.s.book.hold(1, 7, other);
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        for (int i = 0; i < 60; ++i) CHECK(r.step());
        r.s.book.hold(1, 7, other | kRest);
        if (other & KILN_ROUTINES_HOLD_PASSIVE) r.s.book.hold(1, 7, kRest);  // PASSIVE takes KEEP_HOME only
        CHECK_EQ(r.until_rest(), int{kRestAfter});
        // released and held again between two steps: a new hold, which has to become quiet itself
        CHECK_EQ(r.s.book.release(1, 7), KILN_OK);
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        r.s.book.hold(1, 7, kRest);
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        CHECK_EQ(r.until_rest(), int{kRestAfter});
    }
    CHECK_EQ(Rester().s.book.hold(1, 7, kRest | KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME), KILN_ERR_INVALID_ARGUMENT);
    // a hold without the flag when Pre reads the book, with it again in the host's Pre: the worker of this step runs, so the
    // answer of the last step is no longer one
    Rester host;
    host.s.book.hold(1, 7, kRest);
    CHECK(host.until_rest() > 0);
    CHECK_EQ(host.rests(), KILN_OK);
    host.s.book.hold(1, 7, 0);
    host.s.pre([&] {
        host.s.book.hold(1, 7, kRest);
        CHECK_EQ(host.rests(), KILN_ERR_NOT_FOUND);
    });
    host.s.world.run(host.v, &Rester::whole_worker);
    host.s.post();
    CHECK_EQ(host.v.threads.size(), size_t{kRestAfter} + 1);
    CHECK_EQ(host.until_rest(), int{kRestAfter});
}

void test_rest_worker_yields_to_a_routine() {
    const std::string plan = wire("a:day", Kind::Idle, {all_day(Kind::Roam)});
    uint64_t ticket = 0;
    // the routine after the hold: from the call on he is not the brain's, and the routine is not suspended by it
    Rester r;
    r.s.book.hold(1, 7, kRest | KILN_ROUTINES_HOLD_KEEP_HOME);
    CHECK(r.until_rest() > 0);
    r.s.assign(2, 7, plan);
    CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    r.v.state() = native::DecideTask;
    CHECK(r.step());
    CHECK(has(r.s.inspect(7), "\"assignment\":\"Assigned\"") && r.v.state() == native::Roam);  // the plan's, not the hold's Idle
    r.v.state() = native::Idle;
    for (int i = 0; i < 100; ++i) CHECK(r.step());  // the routine needs the worker also while he stands
    CHECK(has(r.s.inspect(7), "\"assignment\":\"Assigned\""));
    // a command suspends it as ever; then the hold stands him, and the brain gets him
    r.send(native::Roam);
    CHECK(r.step());
    CHECK(has(r.s.inspect(7), "\"assignment\":\"ManualSuspended\""));
    r.v.state() = native::DecideTask;
    CHECK(r.step() && r.v.state() == native::Idle && r.v.vanilla == 0);
    CHECK_EQ(r.until_rest(), int{kRestAfter});
    CHECK_EQ(r.rests(), KILN_OK);
    // resumed: his routine again, from the call on
    CHECK_EQ(r.s.book.resume(2, 7, &done, nullptr, &ticket), KILN_OK);
    CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    for (int i = 0; i < 60; ++i) CHECK(r.step());
    CHECK(has(r.s.inspect(7), "\"assignment\":\"Assigned\""));
    // removed: the brain's
    CHECK_EQ(r.s.book.remove(2, 7, &done, nullptr, &ticket), KILN_OK);
    CHECK_EQ(r.until_rest(), int{kRestAfter});
    // the hold after the routine, and the hold going first
    Rester q;
    q.s.assign(2, 7, plan);
    q.step();
    q.s.book.hold(1, 7, kRest);
    for (int i = 0; i < 100; ++i) CHECK(q.step());
    CHECK_EQ(q.rests(), KILN_ERR_NOT_FOUND);
    CHECK(has(q.s.inspect(7), "\"assignment\":\"Assigned\""));
    q.s.book.release(1, 7);
    for (int i = 0; i < 100; ++i) CHECK(q.step());
    CHECK(has(q.s.inspect(7), "\"assignment\":\"Assigned\""));
    // a saved routine bound again counts from the call on as well; a fight still suspends one
    Rester b;
    b.s.book.hold(1, 7, kRest);
    CHECK(b.until_rest() > 0);
    CHECK_EQ(b.s.book.restore(2, 7, plan, 5, false, "", &done, nullptr, &ticket), KILN_OK);
    CHECK_EQ(b.rests(), KILN_ERR_NOT_FOUND);
    b.step();
    b.s.book.hold(1, 7, kRest | kSkip);
    b.step();
    CHECK(has(b.s.inspect(7), "\"assignment\":\"ManualSuspended\""));
    // a GoTo that got him up for the brain, still on its way when the owner resumes the routine, does not suspend it again
    Rester g;
    g.s.assign(2, 7, plan);
    g.step();
    g.s.book.hold(1, 7, 0);
    g.step();
    g.s.book.hold(1, 7, kRest);
    g.step();
    CHECK_EQ(g.s.book.resume(2, 7, &done, nullptr, &ticket), KILN_OK);
    g.send(native::Roam);
    g.step();
    CHECK(has(g.s.inspect(7), "\"assignment\":\"Assigned\""));
}

void test_rest_worker_ends_for_good() {
    const auto awake = [](Rester& r) {
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        for (int i = 0; i < 4 * kRestAfter; ++i) CHECK(r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    };
    // the brain's mod unloads
    Rester owner;
    owner.s.book.hold(3, 7, kRest);
    CHECK(owner.until_rest() > 0);
    owner.s.book.revoke_owner(3);
    awake(owner);
    CHECK(!owner.s.book.held(7));
    // his definition goes: Kiln.Creatures lets him go
    Rester released;
    released.s.book.hold(1, 7, kRest | KILN_ROUTINES_HOLD_KEEP_HOME);
    CHECK(released.until_rest() > 0);
    released.s.book.release(1, 7);
    awake(released);
    // the world ends and another starts: nothing of the hold is left
    Rester world;
    world.s.book.hold(1, 7, kRest);
    CHECK(world.until_rest() > 0);
    world.s.book.stop();
    awake(world);
    CHECK_EQ(world.s.book.holding(), 0u);
    // he leaves the world: not at rest from that Pre on, and who comes back under his id starts awake
    Rester gone;
    gone.s.book.hold(1, 7, kRest);
    CHECK(gone.until_rest() > 0);
    const uintptr_t at = gone.s.where[7];
    gone.s.where.erase(7);
    gone.s.pre();
    CHECK_EQ(gone.rests(), KILN_ERR_NOT_FOUND);
    gone.s.post();
    CHECK_EQ(gone.rests(), KILN_ERR_NOT_FOUND);
    gone.s.where[7] = at;
    CHECK_EQ(gone.until_rest(), int{kRestAfter});
    // a villager at another address than Pre saw, or another world's copy of him: the game's worker
    Villager copy(7);
    copy.state() = native::Idle;
    gone.s.pre();
    gone.s.world.run(copy, &Rester::whole_worker);
    gone.s.post();
    CHECK_EQ(copy.threads.size(), 1u);
}

// The jobs rest and wake many villagers while the tick thread, between the steps, sends, holds, releases and asks.
void test_rest_worker_threads() {
    constexpr uint32_t kVillagers = 8;
    Service s;
    std::vector<std::unique_ptr<Villager>> all;
    std::vector<std::unique_ptr<CommandList>> lists;
    for (uint32_t i = 0; i < kVillagers; ++i) {
        all.push_back(std::make_unique<Villager>(100 + i));
        lists.push_back(std::make_unique<CommandList>());
        lists.back()->clear();
        all.back()->put(0x4d8, lists.back()->list);
        all.back()->state() = native::Idle;
        s.where[100 + i] = all.back()->dynamic();
    }
    uint64_t asleep = 0, ran = 0;
    for (int step = 0; step < 400; ++step) {
        for (uint32_t i = 0; i < kVillagers; ++i) {
            lists[i]->clear();
            if (step % (50 + 7 * i) == 0) lists[i]->add(100 + i);
            if (step % 90 == 0) s.book.hold(1, 100 + i, kRest);
            if (step % 90 == 80 && i % 2) s.book.release(1, 100 + i);
        }
        std::vector<size_t> before;
        for (auto& v : all) before.push_back(v->threads.size());
        s.pre();
        std::vector<std::thread> jobs;
        for (auto& v : all)
            jobs.emplace_back([&, x = v.get()] {
                x->script = [](Villager&) {};
                s.world.engine.on_worker(x->ctx);
            });
        for (auto& j : jobs) j.join();
        s.post();
        for (uint32_t i = 0; i < kVillagers; ++i) {
            const bool rested = all[i]->threads.size() == before[i];
            CHECK_EQ(s.book.worker_rests(100 + i), rested ? KILN_OK : KILN_ERR_NOT_FOUND);
            ++(rested ? asleep : ran);
        }
    }
    CHECK(asleep > 200 && ran > 200);
}

// Since 1.0: a brain drives him. kiln.creature_control has his SteeringAgent, and the game calls his worker no more.
struct Driven : Rester {
    explicit Driven(uint32_t flags = kRest) {
        v.walks_list = true;
        CHECK_EQ(s.book.hold(1, 7, flags), KILN_OK);
        CHECK(until_rest() > 0);
        CHECK_EQ(rests(), KILN_OK);
        steering = false;
        for (int i = 0; i < 5; ++i) step();
        CHECK_EQ(rests(), KILN_OK);
        v.took.clear();
        v.calls.clear();
    }
    uint32_t kept() const { return s.book.kept(7); }
    // he gets it back, and everything kept for him is his worker's again
    void back() { steering = true; }
};

void test_driven_he_stays_at_rest() {
    Driven r;
    const uint64_t rested = r.s.world.engine.stats.rested_workers.load();
    for (int i = 0; i < 2000; ++i) {
        CHECK(!r.step());
        CHECK_EQ(r.rests(), KILN_OK);
    }
    CHECK_EQ(r.s.world.engine.stats.rested_workers.load(), rested);  // the game never called it
    CHECK_EQ(r.s.world.engine.stats.away_steps.load(), 2005u);
    // the drive ends: his worker is called again, and rests on
    r.back();
    CHECK(!r.step());
    CHECK_EQ(r.rests(), KILN_OK);
    CHECK_EQ(r.s.world.engine.stats.rested_workers.load(), rested + 1);
    // who was awake when the calls stopped is not at rest before his worker rested
    Rester awake;
    awake.s.book.hold(1, 7, kRest);
    for (int i = 0; i < kRestAfter / 2; ++i) CHECK(awake.step());
    awake.steering = false;
    for (int i = 0; i < 4 * kRestAfter; ++i) {
        CHECK(!awake.step());
        CHECK_EQ(awake.rests(), KILN_ERR_NOT_FOUND);
    }
    awake.steering = true;
    CHECK(awake.until_rest() > 0);
    CHECK_EQ(awake.rests(), KILN_OK);
}

void test_driven_he_is_let_go_in_the_step_something_wants_him() {
    const auto let_go = [](Rester& r) {
        CHECK(!r.step());
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
    };
    const auto stays_so_until_his_worker_rested = [&](Rester& r) {
        for (int i = 0; i < 5; ++i) let_go(r);
        r.steering = true;
        CHECK_EQ(r.until_rest(), int{kRestAfter});
        CHECK_EQ(r.rests(), KILN_OK);
    };
    // a player's talk: turning to them, greeting, a conversation. A player near him or the forced evening is not one
    for (uint8_t bit : {1, 2, 8}) {
        Driven r;
        r.v.common[0] = bit;
        let_go(r);
        r.v.common[0] = 0;
        stays_so_until_his_worker_rested(r);
    }
    for (uint8_t bit : {4, 0x10}) {
        Driven r;
        r.v.common[0] = bit;
        CHECK(!r.step());
        CHECK_EQ(r.rests(), KILN_OK);
    }
    // another program of the game's writes his state
    for (uint8_t state = 0; state < native::StateCount; ++state) {
        if (state == native::Idle) continue;
        Driven r;
        r.v.state() = state;
        let_go(r);
        r.v.state() = native::Idle;
        stays_so_until_his_worker_rested(r);
    }
    // a command of the game's, a player's summon among them; somebody else's is not his
    for (uint32_t type : {0u, 1u}) {
        Driven r;
        r.commands.add(1000);
        CHECK(!r.step());
        CHECK_EQ(r.rests(), KILN_OK);
        for (int i = 0; i < 40; ++i) r.commands.add(1000 + i);
        r.tell(type, 5);
        let_go(r);
    }
    // another hold and a routine: from the call on, before the next step
    for (uint32_t other : {uint32_t{KILN_ROUTINES_HOLD_KEEP_HOME}, KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME, uint32_t{kSkip}}) {
        Driven r;
        r.s.book.hold(1, 7, other);
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        let_go(r);
        r.s.book.hold(1, 7, kRest);
        let_go(r);
    }
    Driven routine;
    routine.s.assign(2, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    CHECK_EQ(routine.rests(), KILN_ERR_NOT_FOUND);
    for (int i = 0; i < 5; ++i) let_go(routine);
    routine.back();
    for (int i = 0; i < 100; ++i) CHECK(routine.step());
    CHECK_EQ(routine.rests(), KILN_ERR_NOT_FOUND);
    // resting goes off on this build while he is driven
    Driven off;
    off.s.book.set_hold_flags(kHoldFlags & ~kRestFlags);
    let_go(off);
    // his body is another one from one step to the next
    Driven other;
    other.body = 2;
    let_go(other);
    // a drive that takes no SteeringAgent of his: his worker is called, and what it says counts
    Driven called;
    called.s.pre();
    called.v.common[0] = 1;
    called.s.world.run(called.v, &Rester::whole_worker);
    called.v.common[0] = 0;
    called.s.post();
    CHECK_EQ(called.rests(), KILN_ERR_NOT_FOUND);
}

void test_driven_what_is_sent_to_him_is_kept() {
    using Took = std::vector<int>;
    // one command: his worker takes it in its first update, once
    Driven one;
    one.tell(1, 11);
    CHECK(!one.step());
    CHECK_EQ(one.kept(), 1u);
    for (int i = 0; i < 5; ++i) CHECK(!one.step());
    CHECK(one.v.took.empty());
    one.back();
    CHECK(one.step());
    CHECK(one.v.took == Took{11} && one.v.state() == native::Roam && one.kept() == 0);
    for (int i = 0; i < 100; ++i) CHECK(one.step());
    CHECK(one.v.took == Took{11});
    one.v.state() = native::Idle;
    CHECK_EQ(one.until_rest(), int{kRestAfter});
    CHECK_EQ(one.s.world.engine.stats.kept_commands.load(), 1u);
    CHECK_EQ(one.s.world.engine.stats.handed_commands.load(), 1u);
    // several, and more in the steps in which he takes them: in the order they were sent, one an update, each once
    Driven many;
    for (int i = 1; i <= 3; ++i) {
        many.tell(1, static_cast<float>(i));
        many.tell(1, 100);  // the game's worker takes the first of a step and no other
        many.step();
    }
    CHECK_EQ(many.kept(), 3u);
    many.back();
    many.tell(1, 4);
    CHECK(many.step());
    many.tell(1, 5);
    CHECK(many.step());
    for (int i = 0; i < 10; ++i) CHECK(many.step());
    CHECK((many.v.took == Took{1, 2, 3, 4, 5}));
    many.tell(1, 6);  // and from here on his worker reads its own list
    CHECK(many.step());
    CHECK((many.v.took == Took{1, 2, 3, 4, 5, 6}));
    // driven again before he had them all: the rest waits for the next time
    Driven twice;
    for (int i = 1; i <= 3; ++i) twice.tell(1, static_cast<float>(i)), twice.step();
    twice.back();
    CHECK(twice.step());
    twice.steering = false;
    twice.tell(1, 4);
    CHECK(!twice.step() && !twice.step());
    twice.back();
    for (int i = 0; i < 5; ++i) CHECK(twice.step());
    CHECK((twice.v.took == Took{1, 2, 3, 4}));
    // a Reset: its home is his home also where the hold keeps the home, and in Start a GoTo is nothing, as the game has it
    Driven reset(kRest | KILN_ROUTINES_HOLD_KEEP_HOME);
    reset.v.trackers(true);
    reset.v.set_home(1, 2, 3);
    reset.tell(0, 50);
    reset.step();
    reset.tell(1, 60);
    reset.step();
    reset.back();
    CHECK(reset.step() && reset.step());
    CHECK((reset.v.took == Took{50, 60}) && reset.v.state() == native::Start && reset.v.home_is(50, 1, 1));
    // it suspends a routine that was assigned meanwhile, as any manual command does
    Driven routine;
    routine.tell(1, 7);
    routine.step();
    routine.s.assign(2, 7, wire("a:day", Kind::Idle, {all_day(Kind::Roam)}));
    routine.step();
    CHECK(has(routine.s.inspect(7), "\"assignment\":\"Assigned\""));
    routine.back();
    CHECK(routine.step());
    CHECK(routine.v.took == Took{7} && has(routine.s.inspect(7), "\"assignment\":\"ManualSuspended\""));
}

void test_driven_the_hold_ends_and_what_was_kept_is_still_his() {
    using Took = std::vector<int>;
    // his brain threw, or its mod is gone: he has no hold any more, and his SteeringAgent takes some steps to come back
    for (int how : {0, 1}) {
        Driven r(how ? kRest : kRest | KILN_ROUTINES_HOLD_KEEP_HOME);
        r.tell(1, 1);
        r.step();
        if (how) r.s.book.revoke_owner(1);
        else r.s.book.release(1, 7);
        CHECK_EQ(r.rests(), KILN_ERR_NOT_FOUND);
        r.tell(1, 2);
        CHECK(!r.step());
        for (int i = 0; i < 4; ++i) CHECK(!r.step());
        CHECK(!r.s.book.held(7) && r.s.book.attending());
        r.back();
        for (int i = 0; i < 4; ++i) CHECK(r.step());
        CHECK((r.v.took == Took{1, 2}));
        CHECK(!r.s.book.attending());  // his worker runs, and nothing waits: the book is done with him
        const int looks = r.looks;
        for (int i = 0; i < 100; ++i) CHECK(r.step());
        CHECK_EQ(r.looks, looks);
    }
    // nothing sent: only until his worker is back
    Driven quiet;
    quiet.s.book.release(1, 7);
    CHECK(!quiet.step() && quiet.s.book.attending());
    quiet.back();
    CHECK(quiet.step() && !quiet.s.book.attending());
    // a hold that never rests him asks for nothing of it
    Rester plain;
    plain.s.book.hold(1, 7, KILN_ROUTINES_HOLD_KEEP_HOME);
    for (int i = 0; i < 100; ++i) CHECK(plain.step());
    CHECK(!plain.s.book.attending() && plain.looks == 0);
}

void test_driven_nothing_kept_outlives_him() {
    // he is gone; who comes back under his id gets nothing of it, also when it is there in the next step already
    for (bool at_once : {false, true}) {
        Driven r;
        r.tell(1, 1);
        r.step();
        CHECK_EQ(r.kept(), 1u);
        const uintptr_t at = r.s.where[7];
        if (!at_once) {
            r.s.where.erase(7);
            r.step();
            CHECK_EQ(r.kept(), 0u);
            r.s.where[7] = at;
        }
        r.body = 2;
        r.back();
        for (int i = 0; i < 20; ++i) r.step();
        CHECK(r.v.took.empty());
    }
    // a look that could not read which generation he is says nothing: he is the same, until one says he is another
    Driven look;
    look.body = 5ull << 32 | 1;
    look.step();
    look.tell(1, 1);
    look.step();
    look.body = 1;
    look.step();
    CHECK_EQ(look.kept(), 1u);
    look.body = 5ull << 32 | 1;
    look.step();
    CHECK_EQ(look.kept(), 1u);
    look.body = 6ull << 32 | 1;
    look.step();
    CHECK_EQ(look.kept(), 0u);
    // the world stops: nothing goes into the next, and the stopping thread reads nothing of him
    Driven world;
    world.tell(1, 1);
    world.step();
    const int looks = world.looks;
    world.s.book.stop();
    CHECK_EQ(world.looks, looks);
    CHECK(!world.s.book.attending());
    world.back();
    for (int i = 0; i < 20; ++i) CHECK(world.step());
    CHECK(world.v.took.empty());
    // a fight skips his worker: he takes no command in it, and none of before it afterwards
    Driven fight;
    fight.tell(1, 1);
    fight.step();
    fight.s.book.hold(1, 7, kSkip);
    fight.tell(1, 2);
    fight.step();
    fight.step();
    fight.s.book.hold(1, 7, kRest);
    fight.back();
    CHECK(fight.until_rest() > 0);
    CHECK(fight.v.took.empty());
}

void test_driven_the_limit_drops_the_oldest_and_says_so_once() {
    Driven r;
    for (uint32_t i = 1; i <= Kept::kMost + 4; ++i) {
        r.tell(1, static_cast<float>(i));
        r.step();
        CHECK_EQ(r.kept(), std::min(i, Kept::kMost));
        CHECK_EQ(r.s.book.take_overrun().size(), i == Kept::kMost + 1 ? 1u : 0u);
    }
    r.back();
    r.tell(1, 99);
    for (uint32_t i = 0; i < 2 * Kept::kMost; ++i) CHECK(r.step());
    CHECK_EQ(r.v.took.size(), size_t{Kept::kMost});
    CHECK_EQ(r.v.took.front(), 6);  // 1 to 4, and 5 for the last
    CHECK_EQ(r.v.took.back(), 99);
    CHECK(std::is_sorted(r.v.took.begin(), r.v.took.end()));
    CHECK(r.s.book.take_overrun().empty());
}

// Many villagers are driven, sent to and let go while the jobs of the others run: each command is taken once, in order.
void test_driven_threads() {
    constexpr uint32_t kVillagers = 8;
    Service s;
    std::vector<std::unique_ptr<Villager>> all;
    std::vector<std::unique_ptr<CommandList>> lists;
    std::vector<uint8_t> out(kVillagers, 0);
    s.book.set_looker([&](uint32_t npc, Stance& now) {
        Villager& v = *all[npc - 100];
        now = Stance{npc, !out[npc - 100], v.state() == native::Idle, false};
        return true;
    });
    for (uint32_t i = 0; i < kVillagers; ++i) {
        all.push_back(std::make_unique<Villager>(100 + i));
        lists.push_back(std::make_unique<CommandList>());
        lists.back()->clear();
        all.back()->put(0x4d8, lists.back()->list);
        all.back()->state() = native::Idle;
        all.back()->walks_list = true;
        s.where[100 + i] = all.back()->dynamic();
        s.book.hold(1, 100 + i, kRest);
    }
    std::vector<int> sent(kVillagers, 0);
    uint64_t driven = 0;
    for (int step = 0; step < 600; ++step) {
        std::vector<Command> events;
        for (uint32_t i = 0; i < kVillagers; ++i) {
            lists[i]->clear();
            if (step > 60 && step % (11 + i) == 0) lists[i]->add(100 + i, 1, static_cast<float>(++sent[i]));
            for (const Command& c : lists[i]->events()) events.push_back(c);
            out[i] = s.book.worker_rests(100 + i) == KILN_OK || (out[i] && step % 5);
            driven += out[i];
            if (all[i]->state() == native::Roam) all[i]->state() = native::Idle;
        }
        s.pre();
        std::vector<std::thread> jobs;
        for (uint32_t i = 0; i < kVillagers; ++i) {
            if (out[i]) continue;
            jobs.emplace_back([&, x = all[i].get()] {
                x->script = [](Villager& v) { entry_commands(v.ctx); };
                s.world.engine.on_worker(x->ctx);
            });
        }
        for (auto& j : jobs) j.join();
        s.post(events);
    }
    for (uint32_t i = 0; i < kVillagers; ++i) {
        CHECK(sent[i] > 20);
        CHECK_EQ(static_cast<int>(all[i]->took.size() + s.book.kept(100 + i)), sent[i]);
        for (size_t n = 0; n < all[i]->took.size(); ++n) CHECK_EQ(all[i]->took[n], static_cast<int>(n) + 1);
    }
    CHECK(driven > 200);
}

// ----------------------------------------------------------------------------- since 1.0: travel in the book ----

KilnRoutinePlace place_at(float x, float y, float z, uint32_t why = KILN_ROUTINE_WHY_NONE) {
    KilnRoutinePlace p{};
    p.size = sizeof p;
    p.why = why;
    p.position[0] = x, p.position[1] = y, p.position[2] = z;
    return p;
}
Fix fix_at(float x, float y, float z, int32_t teleports = 5) {
    Fix f;
    f.pos[0] = x, f.pos[1] = y, f.pos[2] = z;
    f.entity = 7;
    f.session = 1;
    f.minute = 0;
    f.surface = [](KilnOwner, const float*, const float*) { return Surface::Clear; };
    f.teleports = teleports;
    f.has_home = true;
    f.home[0] = 0, f.home[1] = 20, f.home[2] = 0;
    return f;
}
uint64_t invocation_in(const std::string& e) {
    const size_t at = e.find("\"invocation\":");
    return at == std::string::npos ? 0 : std::strtoull(e.c_str() + at + 13, nullptr, 10);
}
// the task events since `from`, each as "<from>><to>:<reason>"
std::string task_events(const Service& s, size_t from) {
    std::string out;
    for (size_t i = from; i < s.events.size(); ++i) {
        const std::string& e = s.events[i];
        if (!has(e, "\"type\":\"task\"")) continue;
        auto field = [&](const char* name) {
            const size_t at = e.find(std::string("\"") + name + "\":");
            if (at == std::string::npos) return std::string("?");
            size_t b = at + std::strlen(name) + 3;
            if (e[b] == '"') return e.substr(b + 1, e.find('"', b + 1) - b - 1);
            return e.substr(b, e.find_first_of(",}", b) - b);
        };
        if (!out.empty()) out += ' ';
        out += field("from") + ">" + field("to") + ":" + field("reason");
    }
    return out;
}
// one walking villager of a Service with a travel plan of mod "m", owner 1: assigned, his place set, his first walk made
struct Traveller {
    Service s;
    Villager v{7};
    size_t mark = 0;
    explicit Traveller(const Window& w, Kind fallback = Kind::Idle) {
        s.assign(1, 7, wire("m:trip", fallback, {w}));
        const KilnRoutinePlace p = place_at(100, 20, 100);
        CHECK_EQ(s.book.set_place(1, 7, w.place, &p), KILN_OK);
        v.trackers(true);
        s.where[7] = v.dynamic();
        s.fixes[7] = fix_at(0, 20, 0);
        s.pre();
        s.world.update(v);
        s.post();
        CHECK(v.state() == native::Roam && target_is(v, 100, 20, 100));
        mark = s.events.size();
    }
    std::string since() {
        std::string e = task_events(s, mark);
        mark = s.events.size();
        return e;
    }
    // the game's walk ends in this step (0 reached its point, 1 failed, 2 the walker gave the point up); Pre judges at
    // the next step
    void walk_ends(uint8_t condition = 0) {
        s.pre();
        if (condition == 2) {
            v.target(0, 0, 0);
            s.world.run(v, &interrupt_pass);
        } else {
            v.state() = native::Roam;
            s.world.run(v, condition == 0 ? +[](Villager& x) { g_engine->game.finish_state(x.ctx, 0); }
                                          : +[](Villager& x) { g_engine->game.finish_state(x.ctx, 1); });
            v.state() = native::Idle;  // Roam finishes to Idle in the game (the stub's table goes through FinishTask)
        }
        s.post();
        s.tick();
    }
};

void test_travel_places_in_the_book() {
    Service s;
    const KilnRoutinePlace p = place_at(100, 20, 100);
    std::string problem;
    // a place is a mod's: the owner must be bound to one (claim_mod, or an assign) first
    CHECK_EQ(s.book.set_place(1, 7, "market", &p, &problem), KILN_ERR_INVALID_ARGUMENT);
    CHECK(has(problem, "no mod is bound"));
    s.assign(1, 7, wire("m:trip", Kind::Idle, {go_to("market")}));
    CHECK_EQ(s.book.set_place(1, 7, "market", &p), KILN_OK);
    CHECK_EQ(s.book.places(), 1u);
    CHECK_EQ(s.book.set_place(0, 7, "market", &p), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.set_place(1, 0, "market", &p), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.set_place(1, 7, "", &p), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(s.book.set_place(1, 7, "m:market", &p), KILN_ERR_INVALID_ARGUMENT);
    for (int bad = 0; bad < 6; ++bad) {
        KilnRoutinePlace q = p;
        if (bad == 0) q.position[1] = std::numeric_limits<float>::quiet_NaN();
        if (bad == 1) q.position[2] = std::numeric_limits<float>::infinity();
        if (bad == 2) q.position[0] = q.position[1] = q.position[2] = 0;  // the game's "no point"
        if (bad == 3) q.size = 8;
        if (bad == 4) q.why = 99;
        if (bad == 5) q.why = KILN_ROUTINE_WHY_JOB_FAILED;  // a job's result, not a place's
        CHECK_EQ(s.book.set_place(1, 7, "market", &q), KILN_ERR_INVALID_ARGUMENT);
    }
    // a place with none now (why), and gone (null)
    const KilnRoutinePlace none = place_at(0, 0, 0, KILN_ROUTINE_WHY_TARGET_GONE);
    CHECK_EQ(s.book.set_place(1, 7, "market", &none), KILN_OK);
    CHECK_EQ(s.book.set_place(1, 7, "market", nullptr), KILN_OK);
    CHECK_EQ(s.book.places(), 0u);
    CHECK_EQ(s.book.set_place(1, 7, "market", nullptr), KILN_OK);  // gone already: no error
    // places go with their owner's revocation (at the next Pre) and with the world's stop
    CHECK_EQ(s.book.set_place(1, 7, "market", &p), KILN_OK);
    CHECK_EQ(s.book.set_place(1, 8, "home", &p), KILN_OK);
    s.book.revoke_owner(1);
    s.tick();
    CHECK_EQ(s.book.places(), 0u);
    Service t;
    t.assign(1, 7, wire("m:trip", Kind::Idle, {go_to("market")}));
    CHECK_EQ(t.book.set_place(1, 7, "market", &p), KILN_OK);
    t.book.stop();
    CHECK_EQ(t.book.places(), 0u);
    // travel off on this build: a plan with a travel window is unavailable, not wrong; other plans as before
    Service u;
    u.book.set_travel(false);
    u.assign(1, 7, wire("m:trip", Kind::Idle, {go_to("market")}), KILN_ERR_UNAVAILABLE, "do not serve");
    u.assign(1, 8, wire("m:day", Kind::Idle, {all_day(Kind::Roam)}));
}

void test_travel_arrives_only_where_the_server_has_him() {
    // On his way: nothing. 2.9 m across and 1.4 m up of the place: there, at Pre (never at the walk's end, never by time)
    Traveller t(go_to("market", 3000, 1500));
    t.s.fixes[7] = fix_at(60, 20, 60);
    t.s.tick();
    t.s.tick();
    CHECK(t.since().empty());
    t.s.fixes[7] = fix_at(102.9f, 21.4f, 100);
    t.s.tick();
    CHECK_STR(t.since(), "Started>Completed:null");
    CHECK(has(t.s.inspect(7), "\"assignment\":\"Assigned\""));
    // he stays: the next decision in the window stands him there under the same invocation
    t.s.pre();
    t.v.state() = native::DecideTask;
    t.s.world.update(t.v);
    t.s.post();
    CHECK(t.since().empty() && t.v.state() == native::Idle);

    // within the radius across but a floor above: the walk ended there, refused OtherFloor, the fallback once
    Traveller f(go_to("market", 3000, 1500));
    f.s.fixes[7] = fix_at(101, 23.0f, 100);
    f.walk_ends(0);
    CHECK_STR(f.since(), "Started>Refused:OtherFloor");
    f.s.pre();
    f.v.state() = native::DecideTask;
    f.s.world.update(f.v);
    f.s.post();
    CHECK(f.v.state() == native::Idle && has(f.s.events.back(), "\"task\":\"idle\""));
    // the walk ended short of the place: ShortOfPlace; a point the walker gave up: Unreachable
    Traveller g(go_to("market"));
    g.s.fixes[7] = fix_at(96, 20, 100);
    g.walk_ends(1);
    CHECK_STR(g.since(), "Started>Refused:ShortOfPlace");
    Traveller h(go_to("market"));
    h.s.fixes[7] = fix_at(40, 20, 40);
    h.walk_ends(2);
    CHECK_STR(h.since(), "Started>Refused:Unreachable");
    CHECK(h.v.state() == native::Idle);
    // An unreadable worker cannot acquire or keep a job.
    Traveller n(go_to("market"));
    n.s.locating = false;
    n.s.fixes[7] = fix_at(100, 20, 100);
    n.walk_ends(0);
    n.s.tick();
    CHECK_STR(n.since(), "Started>Suspended:Unloaded");
}

// The game's walk fails and its next decision comes in the same worker call, before Pre could judge the walk (seen on a
// server: the walk to a floor above was closed as Interrupted and made again at once, for ever). Inside the game's
// FinishState, or right after it through FinishTask.
void test_travel_a_failed_walk_is_refused_before_the_next_decision() {
    for (const bool inside : {true, false}) {
        // with him at `f`: what the failed walk's step says, then what the next decision does
        const auto fails = [&](Traveller& t, const Fix& f) {
            t.v.fail_to_decide = inside;
            t.v.finish_to_decide = false;
            t.s.fixes[7] = f;
            t.s.pre();
            t.v.state() = native::Roam;
            t.s.world.run(t.v, inside ? +[](Villager& x) { g_engine->game.finish_state(x.ctx, 1); }
                                      : +[](Villager& x) {
                                            g_engine->game.finish_state(x.ctx, 1);  // to FinishTask
                                            g_engine->game.finish_state(x.ctx, 0);  // to DecideTask
                                        });
            t.s.post();
            return t.since();
        };
        Traveller floor(go_to("market", 3000, 1500));
        CHECK_STR(fails(floor, fix_at(101, 23.0f, 100)), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");
        // the fallback, once; the next decision tries the window again
        CHECK(floor.v.state() == native::Idle && has(floor.s.events.back(), "\"task\":\"idle\""));
        floor.s.tick();
        CHECK(floor.since().empty());  // Pre finds nothing left to judge
        floor.s.pre();
        floor.v.state() = native::DecideTask;
        floor.s.world.update(floor.v);
        floor.s.post();
        CHECK(floor.v.state() == native::Roam && target_is(floor.v, 100, 20, 100));
        floor.since();
        CHECK_STR(fails(floor, fix_at(101, 23.0f, 100)), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");

        Traveller away(go_to("market"));
        CHECK_STR(fails(away, fix_at(40, 20, 40)), "Started>Refused:ShortOfPlace None>Chosen:null Chosen>Started:null");
        Traveller near(go_to("market"));
        Fix wall = fix_at(100, 20, 100);  // within reach of it, a wall between them
        wall.surface = [](KilnOwner, const float*, const float*) { return Surface::Blocked; };
        CHECK_STR(fails(near, wall), "Started>Refused:Unreachable None>Chosen:null Chosen>Started:null");
        // the place moved while he walked: that walk says nothing about the new spot, he goes there
        Traveller moved(go_to("market"));
        const auto elsewhere = place_at(200, 20, 200);
        CHECK_EQ(moved.s.book.set_place(1, 7, "market", &elsewhere), KILN_OK);
        CHECK_STR(fails(moved, fix_at(40, 20, 40)), "Started>Suspended:Interrupted None>Chosen:null Chosen>Started:null");
        CHECK(moved.v.state() == native::Roam && target_is(moved.v, 200, 20, 200));
    }
    // a FinishState somebody canceled ended nothing: the walk goes on, and the next decision is not its failure
    Traveller kept(go_to("market"));
    kept.s.fixes[7] = fix_at(40, 20, 40);
    kept.s.pre();
    kept.v.state() = native::Roam;
    kept.s.world.run(kept.v, [](Villager& x) {
        const auto frame = g_engine->on_finish_state_before(x.ctx, 1);
        g_engine->on_finish_state_after(x.ctx, 1, frame, false);
        x.state() = native::DecideTask;
        dispatch(x, native::PhaseUpdate);
    });
    kept.s.post();
    CHECK_STR(kept.since(), "Started>Suspended:Interrupted None>Chosen:null Chosen>Started:null");

    // a nested FinishState inside a failed Roam's FinishState must not clear the outer walk's failure
    {
        // (a) inner FinishState enters DecideTask while outer FinishState(1) on Roam is still on the stack
        Traveller nested(go_to("market", 3000, 1500));
        nested.s.fixes[7] = fix_at(101, 23.0f, 100);
        nested.s.pre();
        nested.v.state() = native::Roam;
        nested.s.world.run(nested.v, [](Villager& x) {
            const auto outer = g_engine->on_finish_state_before(x.ctx, 1);
            x.state() = native::FinishTask;
            g_engine->game.finish_state(x.ctx, 0);
            g_engine->on_finish_state_after(x.ctx, 1, outer);
        });
        nested.s.post();
        CHECK_STR(nested.since(), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");
        CHECK(nested.v.state() == native::Idle && has(nested.s.events.back(), "\"task\":\"idle\""));
        nested.s.tick();
        CHECK(nested.since().empty());

        // (b) inner FinishState returns without deciding, then outer enters DecideTask
        Traveller after_inner(go_to("market", 3000, 1500));
        after_inner.s.fixes[7] = fix_at(101, 23.0f, 100);
        after_inner.s.pre();
        after_inner.v.state() = native::Roam;
        after_inner.s.world.run(after_inner.v, [](Villager& x) {
            const auto outer = g_engine->on_finish_state_before(x.ctx, 1);
            x.state() = native::Idle;
            const auto inner = g_engine->on_finish_state_before(x.ctx, 0);
            g_engine->on_finish_state_after(x.ctx, 0, inner);
            x.state() = native::DecideTask;
            dispatch(x, native::PhaseEnter);
            g_engine->on_finish_state_after(x.ctx, 1, outer);
        });
        after_inner.s.post();
        CHECK_STR(after_inner.since(), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");
        CHECK(after_inner.v.state() == native::Idle);

        // (c) re-entrant canceled inner FinishState(1) on Roam leaves outer's failure intact
        Traveller reentrant(go_to("market", 3000, 1500));
        reentrant.s.fixes[7] = fix_at(101, 23.0f, 100);
        reentrant.s.pre();
        reentrant.v.state() = native::Roam;
        reentrant.s.world.run(reentrant.v, [](Villager& x) {
            const auto outer = g_engine->on_finish_state_before(x.ctx, 1);
            const auto inner = g_engine->on_finish_state_before(x.ctx, 1);
            g_engine->on_finish_state_after(x.ctx, 1, inner, false);
            x.state() = native::DecideTask;
            dispatch(x, native::PhaseEnter);
            g_engine->on_finish_state_after(x.ctx, 1, outer);
        });
        reentrant.s.post();
        CHECK_STR(reentrant.since(), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");
        CHECK(reentrant.v.state() == native::Idle);
    }

    // a walk whose point was dropped by the walker, followed by DecideTask in the same worker call before Pre:
    // refused Unreachable (even far from the place, matching Book::judge) and fallback runs once
    {
        Traveller dropped(go_to("market"));
        dropped.s.fixes[7] = fix_at(40, 20, 40);
        dropped.s.pre();
        dropped.v.state() = native::Roam;
        dropped.s.world.run(dropped.v, [](Villager& x) {
            x.target(0, 0, 0);
            interrupt_pass(x);
            x.state() = native::DecideTask;
            dispatch(x, native::PhaseEnter);
        });
        dropped.s.post();
        CHECK_STR(dropped.since(), "Started>Refused:Unreachable None>Chosen:null Chosen>Started:null");
        CHECK(dropped.v.state() == native::Idle && has(dropped.s.events.back(), "\"task\":\"idle\""));
        dropped.s.tick();
        CHECK(dropped.since().empty());
    }

    // a job walk failing straight to DecideTask is refused the same way; a window change enters the new window directly,
    // and entering a non-travel task clears rt.walking so release_travel does not stop a later Roam
    {
        Traveller job(job_at("mill", 30, 3000, 1500));
        job.v.fail_to_decide = true;
        job.s.fixes[7] = fix_at(101, 23.0f, 100);
        job.s.pre();
        job.v.state() = native::Roam;
        job.s.world.run(job.v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 1); });
        job.s.post();
        CHECK_STR(job.since(), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");
        CHECK(job.v.state() == native::Idle);
        job.s.tick();
        CHECK(job.since().empty());

        Service s;
        s.assign(1, 7, wire("m:shift", Kind::Idle, {go_to("market", 3000, 1500, 0, 720), Window{720, 0, false, 0, Kind::Roam}}));
        const KilnRoutinePlace p = place_at(100, 20, 100);
        CHECK_EQ(s.book.set_place(1, 7, "market", &p), KILN_OK);
        Villager v{7};
        v.trackers(true);
        v.now(6, 0);
        s.where[7] = v.dynamic();
        s.fixes[7] = fix_at(101, 23.0f, 100);
        s.pre();
        s.world.update(v);
        s.post();
        CHECK(v.state() == native::Roam && target_is(v, 100, 20, 100));
        const size_t mark = s.events.size();
        v.now(13, 0);
        v.fail_to_decide = true;
        s.pre();
        v.state() = native::Roam;
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 1); });
        s.post();
        CHECK_STR(task_events(s, mark), "Started>Refused:OtherFloor None>Chosen:null Chosen>Started:null");
        CHECK(v.state() == native::Roam && has(s.events.back(), "\"task\":\"roam\""));

        // non-failing switch from a walking travel task to a non-travel Roam clears rt.walking
        Service s2;
        s2.assign(1, 7, wire("m:shift2", Kind::Idle, {go_to("market", 3000, 1500, 0, 720), Window{720, 0, false, 0, Kind::Roam}}));
        CHECK_EQ(s2.book.set_place(1, 7, "market", &p), KILN_OK);
        Villager v2{7};
        v2.trackers(true);
        v2.now(6, 0);
        s2.where[7] = v2.dynamic();
        s2.fixes[7] = fix_at(40, 20, 40);
        s2.pre();
        s2.world.update(v2);
        s2.post();
        CHECK(v2.state() == native::Roam && target_is(v2, 100, 20, 100));
        v2.now(13, 0);
        s2.pre();
        v2.state() = native::DecideTask;
        s2.world.update(v2);
        s2.post();
        CHECK(v2.state() == native::Roam && has(s2.events.back(), "\"task\":\"roam\""));
        s2.book.revoke_owner(1);
        s2.pre();
        s2.world.run(v2, &interrupt_pass);
        s2.post();
        CHECK(v2.state() == native::Roam);
    }
}

void test_travel_teleports_unloads_and_moving_places() {
    // a teleport is never an arrival, also onto the place: Teleported (Suspended), the next decision walks again
    Traveller t(go_to("market"));
    t.s.fixes[7] = fix_at(60, 20, 60, 5);
    t.s.tick();
    t.s.fixes[7] = fix_at(100, 20, 100, 6);
    t.s.tick();
    CHECK_STR(t.since(), "Started>Suspended:Teleported");
    const auto jitter = place_at(100.2f, 20, 100);
    CHECK_EQ(t.s.book.set_place(1, 7, "market", &jitter), KILN_OK);  // still at the landing
    t.s.pre();
    t.v.state() = native::DecideTask;
    t.s.world.update(t.v);
    t.s.post();
    CHECK_STR(t.since(), "None>Chosen:null Chosen>Refused:Teleported");  // a retry cannot credit the landing
    t.s.tick();
    CHECK(t.since().empty());
    // the counter wraps (a byte): a change is a change
    Traveller w(go_to("market"));
    w.s.fixes[7] = fix_at(60, 20, 60, 255);
    w.s.tick();
    w.s.fixes[7] = fix_at(60.2f, 20, 60, 0);
    w.s.tick();
    CHECK_STR(w.since(), "Started>Suspended:Teleported");
    // the game's way home: a teleport that left him nearer his home than it moved him. Refused HomeReturn, the fallback once
    Traveller h(go_to("market"));
    h.s.fixes[7] = fix_at(60, 20, 60, 5);
    h.s.tick();
    h.s.fixes[7] = fix_at(0.5f, 20.2f, -0.5f, 6);
    h.s.tick();
    CHECK_STR(h.since(), "Started>Refused:HomeReturn");
    h.s.pre();
    h.v.state() = native::DecideTask;
    h.s.world.update(h.v);
    h.s.post();
    CHECK(has(h.s.events.back(), "\"task\":\"idle\""));
    // the unstuck step's "where he stands": a small jump far from home is Teleported
    Traveller u(go_to("market"));
    u.s.fixes[7] = fix_at(60, 20, 60, 5);
    u.s.tick();
    u.s.fixes[7] = fix_at(60.5f, 20, 60, 6);
    u.s.tick();
    CHECK_STR(u.since(), "Started>Suspended:Teleported");
    // he left the world while walking: Unloaded
    Traveller l(go_to("market"));
    l.s.where.erase(7);
    l.s.tick();
    CHECK_STR(l.since(), "Started>Suspended:Unloaded");
    // A followed target can move every step even at arrival. Use the new point and the server fix.
    Traveller near(go_to("market"));
    CHECK(near.s.book.travelling());
    CHECK_EQ(near.s.book.set_place(1, 7, "market", &jitter), KILN_OK);
    near.s.fixes[7] = fix_at(100, 20, 100);
    near.s.tick();
    CHECK_STR(near.since(), "Started>Completed:null");
    uint64_t ticket = 0;
    CHECK_EQ(near.s.book.remove(1, 7, &done, nullptr, &ticket), KILN_OK);
    near.s.tick();
    CHECK(near.s.book.tailing(7) && !near.s.book.travelling());
    // the place moves while he walks: the walk aims again at his next update; a walk that ended before Pre saw the move
    // is not refused (it walked to the old point), it aims again
    Traveller m(go_to("market"));
    const KilnRoutinePlace moved = place_at(130, 20, 90);
    CHECK_EQ(m.s.book.set_place(1, 7, "market", &moved), KILN_OK);
    m.s.fixes[7] = fix_at(100, 20, 100);  // at the old point, which is no longer the place
    m.walk_ends(0);
    CHECK(m.since().empty());
    m.s.pre();
    m.s.world.run(m.v, &interrupt_pass);
    m.s.post();
    CHECK(target_is(m.v, 130, 20, 90) && m.v.state() == native::Roam);
    // the same position again: no new serial, the walk keeps its aim
    const uint64_t reaims = m.s.world.engine.stats.reaims.load();
    CHECK_EQ(m.s.book.set_place(1, 7, "market", &moved), KILN_OK);
    m.s.pre();
    m.s.world.run(m.v, &interrupt_pass);
    m.s.post();
    CHECK_EQ(m.s.world.engine.stats.reaims.load(), reaims);
    // withdrawn while walking: Suspended with the why at his next update, where he stands
    const KilnRoutinePlace gone = place_at(0, 0, 0, KILN_ROUTINE_WHY_TARGET_GONE);
    CHECK_EQ(m.s.book.set_place(1, 7, "market", &gone), KILN_OK);
    m.s.pre();
    m.s.world.run(m.v, &interrupt_pass);
    m.s.post();
    CHECK_STR(m.since(), "Started>Suspended:TargetGone");
    CHECK(m.v.state() == native::Idle);
}

void test_server_surface() {
    KilnCapsApi caps{};
    CHECK(!ray_available(nullptr) && !ray_available(&caps));
    static uint32_t state;
    caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
        if (out->size != sizeof *out || std::string_view(name.ptr, name.len) != "queries.voxel_ray") return KILN_ERR_NOT_FOUND;
        out->state = state;
        return KILN_OK;
    };
    state = KILN_CAP_PENDING;
    CHECK(!ray_available(&caps));
    state = KILN_CAP_AVAILABLE;
    CHECK(ray_available(&caps));
    state = KILN_CAP_UNAVAILABLE;
    CHECK(!ray_available(&caps));
    KilnQueriesApi q{};
    const float from[] = {2, 10, 2}, to[] = {3, 10, 2}, above[] = {3, 11, 2}, wall[] = {4, 10, 2};
    CHECK(surface_between(&q, 7, from, to) == Surface::Unknown);
    q.header.size = sizeof q;
    q.ray_voxels_by = [](KilnOwner owner, const KilnQueryRayRequest* r, KilnQueryRayResult* out) -> KilnResult {
        if (owner != 7) return KILN_ERR_UNAVAILABLE;
        out->ok = 1;
        out->hit = (r->from.y >= 10 && r->to.y <= 10) || r->to.x == 4;
        out->position.y = 10;
        return KILN_OK;
    };
    CHECK(surface_between(&q, 7, from, to) == Surface::Clear);
    CHECK(surface_between(&q, 0, from, to) == Surface::Unknown);
    CHECK(surface_between(&q, 7, from, above) == Surface::Blocked);
    CHECK(surface_between(&q, 7, from, wall) == Surface::Blocked);

    Traveller t(go_to("market", 3000, 5000));
    t.s.fixes[7] = fix_at(101, 23, 100);
    t.s.fixes[7].surface = [](KilnOwner, const float*, const float*) { return Surface::Blocked; };
    t.walk_ends();
    CHECK_STR(t.since(), "Started>Refused:Unreachable");
    Traveller u(job_at("mill"));
    u.s.fixes[7] = fix_at(100, 20, 100);
    u.s.fixes[7].entity++;
    u.s.tick();
    CHECK_STR(u.since(), "Started>Suspended:Unloaded");
}

void test_travel_first_step_and_interrupted_work() {
    Traveller t(go_to("market"));
    t.s.fixes[7] = fix_at(100, 20, 100, 6);
    t.s.tick();
    CHECK_STR(t.since(), "Started>Suspended:Teleported");

    Traveller j(job_at("mill"));
    j.s.fixes[7] = fix_at(100, 20, 100);
    j.s.tick();
    CHECK_STR(j.since(), "Started>Working:null");
    const Locator current = [&](uint32_t npc, Fix& f) { f = j.s.fixes.at(npc); return true; };
    std::string state;
    CHECK(j.s.book.inspect(7, state, &current) && has(state, "\"workCurrent\":true"));
    j.s.fixes[7].teleports++;
    CHECK(j.s.book.inspect(7, state, &current) && has(state, "\"workCurrent\":false"));
    j.s.fixes.erase(7);
    j.s.tick();
    CHECK_STR(j.since(), "Working>Suspended:Unloaded");

    Traveller c(job_at("mill"));
    c.s.fixes[7] = fix_at(100, 20, 100);
    c.s.tick();
    const uint64_t id = invocation_in(c.s.events.back());
    c.since();
    CHECK_EQ(c.s.book.settle_job(1, 7, id, 0), KILN_OK);
    CHECK_EQ(c.s.book.hold(1, 7, 0), KILN_OK);
    c.s.tick();
    CHECK_STR(c.since(), "Working>Suspended:ManualSuspended");

    Traveller d(job_at("mill"));
    d.s.fixes[7] = fix_at(100, 20, 100);
    d.s.tick();
    d.since();
    d.s.pre();
    d.s.world.run(d.v, &interrupt_pass);
    CHECK(d.v.state() == native::Idle);
    d.s.world.run(d.v, [](Villager& x) { g_engine->game.set_state(x.ctx, native::WaitingCloseToPlayer); });
    d.s.post();
    CHECK_STR(d.since(), "Working>Suspended:Interrupted");
}

void test_travel_resume_command() {
    // The owner resumes after an ordinary manual command. There was no Follow that could have
    // sent a stale GoTo. A fresh GoTo accepted on the very step of Resume still has priority.
    for (bool followed : {false, true}) {
        Traveller t(go_to("market"));
        if (followed) {
            CHECK_EQ(t.s.book.hold(2, 7, KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM), KILN_OK);
            t.s.tick();
            CHECK_EQ(t.s.book.release(2, 7), KILN_OK);
        } else {
            t.v.command_state = native::Roam;
            t.s.pre();
            t.s.world.run(t.v, [](Villager& x) { entry_commands(x.ctx); });
            t.s.post();
        }
        CHECK(has(t.s.inspect(7), "\"assignment\":\"ManualSuspended\""));
        uint64_t ticket = 0;
        CHECK_EQ(t.s.book.resume(1, 7, &done, nullptr, &ticket), KILN_OK);
        t.s.pre();
        t.v.command_state = native::Roam;
        t.s.world.run(t.v, [](Villager& x) { entry_commands(x.ctx); });
        t.s.post();
        CHECK(has(t.s.inspect(7), followed ? "\"assignment\":\"Assigned\"" : "\"assignment\":\"ManualSuspended\""));
        CHECK_EQ(t.s.world.engine.stats.dropped_intents.load(), followed ? 1u : 0u);
    }
}

// The host refreshes entity places during its Pre, after the routine queue commits, before the worker runs.
void test_travel_managed_pre() {
    for (bool vanished : {false, true}) {
        Traveller t(go_to("market"));
        t.s.fixes[7] = fix_at(100, 20, 100);  // walked into range of the previous sample
        const auto next = vanished ? place_at(0, 0, 0, KILN_ROUTINE_WHY_TARGET_GONE) : place_at(130, 20, 100);
        t.s.pre([&] { CHECK_EQ(t.s.book.set_place(1, 7, "market", &next), KILN_OK); });
        t.s.world.run(t.v, &interrupt_pass);
        t.s.post();
        if (vanished) {
            CHECK_STR(t.since(), "Started>Suspended:TargetGone");
            CHECK(t.v.state() == native::Idle);
        } else {
            CHECK(t.since().empty());
            CHECK(t.v.state() == native::Roam && target_is(t.v, 130, 20, 100));
            t.s.fixes[7] = fix_at(130, 20, 100);
            t.s.tick();
            CHECK_STR(t.since(), "Started>Completed:null");
        }
    }

    // A travel plan must not advance another villager's hold or release by a step.
    {
        Traveller t(go_to("market"));
        Villager other(8);
        t.s.where[8] = other.dynamic();
        t.s.pre([&] { CHECK_EQ(t.s.book.hold(2, 8, KILN_ROUTINES_HOLD_SKIP_WORKER), KILN_OK); });
        t.s.world.update(other);
        t.s.post();
        CHECK_EQ(other.threads.size(), 1u);
        t.s.pre([&] { CHECK_EQ(t.s.book.release(2, 8), KILN_OK); });
        t.s.world.update(other);
        t.s.post();
        CHECK_EQ(t.s.world.engine.stats.skipped_workers.load(), 1u);
        t.s.pre();
        t.s.world.update(other);
        t.s.post();
        CHECK_EQ(other.threads.size(), 2u);
    }

    // An effect submitted in the host Pre hands the seat on at once. Its settlement must
    // still wait for the next Pre and verify the original spot, including through an Idle cycle.
    auto handoff = [](uint32_t why, bool displaced, bool reoffer) {
        Traveller t(job_at("mill"));
        t.s.fixes[7] = fix_at(100, 20, 100);
        t.s.tick();
        const auto id = invocation_in(t.s.events.back());
        CHECK_STR(t.since(), "Started>Working:null");
        t.s.pre([&] {
            CHECK_EQ(t.s.book.settle_job(1, 7, id, 0), KILN_OK);
            const auto wait = place_at(0, 0, 0, why);
            CHECK_EQ(t.s.book.set_place(1, 7, "mill", &wait), KILN_OK);
            t.s.assign(1, 8, wire("m:other", Kind::Idle, {}));
        });
        t.v.state() = native::DecideTask;
        t.s.world.update(t.v);
        t.s.post();
        CHECK(t.since().empty() && t.s.inspect(8).empty());
        if (displaced) t.s.fixes[7] = fix_at(130, 20, 100);
        t.s.pre([&] {
            const Locator current = [&](uint32_t npc, Fix& f) { f = t.s.fixes.at(npc); return true; };
            std::string state;
            CHECK(t.s.book.inspect(7, state, &current) && has(state, "\"taskState\":\"Working\"") && has(state, "\"workCurrent\":false"));
            if (reoffer) {  // even the same point after a wait is a different claim
                const auto point = place_at(100, 20, 100);
                CHECK_EQ(t.s.book.set_place(1, 7, "mill", &point), KILN_OK);
            }
        });
        t.s.post();
        CHECK(!t.s.inspect(8).empty());
        if (displaced || reoffer) CHECK(has(t.since(), "Working>Suspended:"));
        else CHECK_STR(t.since(), "Working>Completed:null");
    };
    for (auto why : {KILN_ROUTINE_WHY_STATION_BUSY, KILN_ROUTINE_WHY_NO_INGREDIENTS, KILN_ROUTINE_WHY_NO_OUTPUT_SPACE}) {
        handoff(why, false, false);
        handoff(why, true, false);
        handoff(why, false, true);
    }
}

void test_travel_freshness_and_release() {
    Traveller dropped(go_to("market"));
    dropped.s.world.run(dropped.v, [](Villager& x) { x.target(0, 0, 0); });
    dropped.s.fixes[7] = fix_at(100, 20, 100);
    dropped.s.tick();
    CHECK_STR(dropped.since(), "Started>Refused:Unreachable");

    Traveller expired(go_to("market", 3000, 1500, 0, 1));
    expired.s.fixes[7] = fix_at(100, 20, 100);
    expired.s.fixes[7].minute = 1;
    expired.s.tick();
    CHECK_STR(expired.since(), "Started>Suspended:Interrupted");

    Traveller gap(go_to("market"));
    gap.s.locating = false;
    gap.s.tick();
    CHECK_STR(gap.since(), "Started>Suspended:Unloaded");
    gap.s.locating = true;
    gap.s.fixes[7] = fix_at(100, 20, 100, 6);
    gap.s.pre();
    gap.v.state() = native::DecideTask;
    gap.s.world.update(gap.v);
    gap.s.post();
    CHECK_STR(gap.since(), "None>Chosen:null Chosen>Refused:Teleported");

    // Neither a new plan nor a missing station at the landing can turn that jump into a job.
    Traveller waiting(job_at("mill"));
    const auto busy = place_at(0, 0, 0, KILN_ROUTINE_WHY_STATION_BUSY);
    CHECK_EQ(waiting.s.book.set_place(1, 7, "mill", &busy), KILN_OK);
    waiting.s.fixes[7] = fix_at(100, 20, 100, 6);
    waiting.s.tick();
    CHECK_STR(waiting.since(), "Started>Suspended:Teleported");
    waiting.s.assign(1, 7, wire("m:second", Kind::Idle, {job_at("mill")}));
    const auto seat = place_at(100, 20, 100);
    CHECK_EQ(waiting.s.book.set_place(1, 7, "mill", &seat), KILN_OK);
    waiting.s.pre();
    waiting.v.state() = native::DecideTask;
    waiting.s.world.update(waiting.v);
    waiting.s.post();
    CHECK_STR(waiting.since(), "None>Chosen:null Chosen>Refused:Teleported");

    for (int change = 0; change < 5; ++change) {
        Traveller j(job_at("mill", 1, 2000, 1000, 0, 1));
        auto& f = j.s.fixes[7];
        f = fix_at(100, 20, 100);
        j.s.tick();
        const auto id = invocation_in(j.s.events.back());
        CHECK_STR(j.since(), "Started>Working:null");
        const Locator current = [&](uint32_t, Fix& out) { out = f; return true; };
        std::string state;
        if (change == 0) ++f.generation;  // same numeric id, position, template and counter
        if (change == 1) ++f.session;
        if (change == 2) ++f.minute;
        if (change == 3) f.surface = [](KilnOwner, const float*, const float*) { return Surface::Blocked; };
        if (change == 4) {
            const auto moved = place_at(101, 20, 100);
            CHECK_EQ(j.s.book.set_place(1, 7, "mill", &moved), KILN_OK);
        }
        CHECK(j.s.book.inspect(7, state, &current) && has(state, "\"workCurrent\":false"));
        CHECK_EQ(j.s.book.settle_job(1, 7, id, 0), change == 4 ? KILN_ERR_NOT_FOUND : KILN_OK);
        j.s.tick();
        CHECK(has(j.since(), "Working>Suspended:"));
    }

    for (int change = 0; change < 4; ++change) {
        Traveller t(go_to("market"));
        if (change == 0) t.s.assign(1, 7, wire("m:other", Kind::Idle, {}));
        else t.s.book.revoke_owner(1);
        if (change == 3) ++t.s.fixes[7].generation;
        t.s.pre();
        if (change == 2) {
            t.v.command_state = native::Roam;
            t.s.world.run(t.v, [](Villager& x) { entry_commands(x.ctx); });
        }
        t.s.world.run(t.v, &interrupt_pass);
        t.s.post();
        CHECK(t.v.state() == (change < 2 ? native::Idle : native::Roam));
        CHECK(t.s.book.tailing(7) == (change != 3));
    }
}

void test_jobs_settle_once() {
    Traveller t(job_at("mill", 30, 2000, 1000));
    t.s.fixes[7] = fix_at(101, 20.5f, 100);
    t.s.tick();
    const std::string working = t.since();
    CHECK_STR(working, "Started>Working:null");
    const uint64_t job = invocation_in(t.s.events.back());
    CHECK(job != 0);
    // through the game's idle cycles: the same job
    t.s.pre();
    t.v.state() = native::DecideTask;
    t.s.world.update(t.v);
    t.s.post();
    CHECK(t.since().empty());
    // only its owner, only that invocation, only a known why, once
    CHECK_EQ(t.s.book.settle_job(1, 7, job + 1, 0), KILN_ERR_NOT_FOUND);
    CHECK_EQ(t.s.book.settle_job(2, 7, job, 0), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(t.s.book.settle_job(1, 8, job, 0), KILN_ERR_NOT_FOUND);
    CHECK_EQ(t.s.book.settle_job(1, 7, job, 99), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(t.s.book.settle_job(1, 7, job, 0), KILN_OK);
    CHECK_EQ(t.s.book.settle_job(1, 7, job, 0), KILN_ERR_NOT_FOUND);
    CHECK_EQ(t.s.book.settle_job(1, 7, job, KILN_ROUTINE_WHY_JOB_FAILED), KILN_ERR_NOT_FOUND);
    t.s.tick();
    CHECK_STR(t.since(), "Working>Completed:null");
    CHECK_EQ(t.s.book.settle_job(1, 7, job, 0), KILN_ERR_NOT_FOUND);  // done: never again
    t.s.tick();
    CHECK(t.since().empty());
    // the next decision in the window starts the next job (a new invocation) where he stands
    t.s.pre();
    t.v.state() = native::DecideTask;
    t.s.world.update(t.v);
    t.s.post();
    t.s.tick();
    CHECK_STR(t.since(), "None>Chosen:null Chosen>Started:null Started>Working:null");
    const uint64_t next = invocation_in(t.s.events.back());
    CHECK(next > job);
    // a failure with its why
    CHECK_EQ(t.s.book.settle_job(1, 7, next, KILN_ROUTINE_WHY_NO_INGREDIENTS), KILN_OK);
    t.s.tick();
    CHECK_STR(t.since(), "Working>Refused:NoIngredients");

    // moved off his place while at work: LeftPlace; a settle of that job is then NOT_FOUND
    Traveller l(job_at("mill"));
    l.s.fixes[7] = fix_at(100, 20, 100);
    l.s.tick();
    const uint64_t j = invocation_in(l.s.events.back());
    l.since();
    l.s.fixes[7] = fix_at(110, 20, 100);
    l.s.tick();
    CHECK_STR(l.since(), "Working>Suspended:LeftPlace");
    CHECK_EQ(l.s.book.settle_job(1, 7, j, 0), KILN_ERR_NOT_FOUND);
    // a settle made, then a command ends the job before Pre: the job keeps how it ended, the settle is dropped
    Traveller c(job_at("mill"));
    c.s.fixes[7] = fix_at(100, 20, 100);
    c.s.tick();
    const uint64_t k = invocation_in(c.s.events.back());
    c.since();
    CHECK_EQ(c.s.book.settle_job(1, 7, k, 0), KILN_OK);
    c.v.command_state = native::Roam;
    c.s.world.run(c.v, [](Villager& x) { entry_commands(x.ctx); });
    c.s.tick();
    CHECK_STR(c.since(), "Working>Suspended:ManualSuspended");
    CHECK(has(c.s.inspect(7), "\"assignment\":\"ManualSuspended\""));
}

void test_routine_starts_from_sleep_and_reports_live_state() {
    // 1. Fresh Assign while villager is already in Sleep (e.g. 07:10 AM with wakeUpTime 8.5 h on a fresh server):
    // Inspect must report his real NativeState (Sleep = 8) on any worker update, and the first interrupt pass wakes
    // him through FinishState(0) -> FinishTask -> DecideTask so the plan starts promptly instead of waiting for wakeUpTime.
    {
        Service s;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 8.5f);
        v.now(7, 10);
        v.state() = native::Sleep;
        v.decision() = native::WantsSleep;
        v.sleep_allowed = true;
        s.where[7] = v.dynamic();
        s.fixes[7] = Fix{{10, 0, 10}, 0, false, {}, 100, 1, 1, 430, nullptr};
        s.assign(1, 7, wire("a:go", Kind::Idle, {go_to("market")}));
        KilnRoutinePlace p{};
        p.size = sizeof p;
        p.position[0] = 30, p.position[1] = 0, p.position[2] = 10;
        CHECK_EQ(s.book.set_place(1, 7, "market", &p), KILN_OK);
        s.pre();
        // Even a paused worker update (no interrupt pass, no state change) reports live NativeState = Sleep (8)
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"assignment\":\"Assigned\"") && has(s.inspect(7), "\"taskState\":\"None\"") &&
              has(s.inspect(7), "\"nativeState\":8"));
        // First interrupt pass: wakes via FinishState(0) -> FinishTask, keeps awake (game sleep check never runs)
        v.calls.clear();
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(t_answer == 0 && count(v.calls, 'Z') == 0 && v.calls == calls({{'F', 0}, {'S', native::FinishTask}}));
        CHECK_EQ(v.state(), native::FinishTask);
        CHECK_EQ(s.world.engine.stats.got_up.load(), 1u);
        CHECK(has(s.inspect(7), "\"nativeState\":17"));
        // Second interrupt pass while still in FinishTask: no second FinishState
        v.calls.clear();
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(t_answer == 0 && v.calls.empty() && v.state() == native::FinishTask);
        CHECK_EQ(s.world.engine.stats.got_up.load(), 1u);
        // FinishTask ends -> DecideTask -> plan's GoTo starts walking immediately
        v.calls.clear();
        s.pre();
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
        s.post();
        CHECK(v.state() == native::Roam && target_is(v, 30, 0, 10));
        CHECK(has(s.inspect(7), "\"task\":\"goTo\"") && has(s.inspect(7), "\"taskState\":\"Started\"") &&
              has(s.inspect(7), "\"nativeState\":7"));
    }

    // 2. Pre-assignment bed trip (FindBed, or GoToTarget with WantsSleep) stops cleanly through DecideTask (not
    // FinishTask, which is only valid after Sleep/Sitting/Interacting and fails with SleepAnimFinish 0x16); a
    // non-sleep GoToTarget (e.g. WantsSit) is left to finish naturally while kept awake.
    for (uint8_t st : {uint8_t{native::FindBed}, uint8_t{native::GoToTarget}}) {
        World w;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 8.5f);
        v.now(7, 10);
        v.sleep_allowed = true;
        v.state() = st;
        v.decision() = native::WantsSleep;
        w.bind(v, wire("a:idle", Kind::Idle, {all_day(Kind::Idle)}));
        w.pre();
        v.calls.clear();
        w.run(v, &interrupt_pass);
        CHECK(t_answer == 0 && count(v.calls, 'Z') == 0 &&
              v.calls == calls({{'S', native::DecideTask}, {'D', native::WantsIdle}, {'S', native::Idle}}));
        CHECK_EQ(v.state(), native::Idle);
        CHECK_EQ(v.failures(), 0u);
        CHECK_EQ(w.engine.stats.got_up.load(), 1u);
        // Next interrupt pass: task is already Idle, no second wake
        v.calls.clear();
        w.run(v, &interrupt_pass);
        CHECK(t_answer == 0 && v.calls.empty() && v.state() == native::Idle);
        CHECK_EQ(w.engine.stats.got_up.load(), 1u);
    }
    {
        World w;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 8.5f);
        v.now(7, 10);
        v.sleep_allowed = true;
        v.state() = native::GoToTarget;
        v.decision() = native::WantsSit;
        w.bind(v, wire("a:idle", Kind::Idle, {all_day(Kind::Idle)}));
        w.pre();
        v.calls.clear();
        w.run(v, &interrupt_pass);
        CHECK(t_answer == 0 && v.calls.empty() && v.state() == native::GoToTarget);
        CHECK_EQ(w.engine.stats.got_up.load(), 0u);
    }

    // 3. Already awake (Idle / Roam) during game sleep window before first decision: kept awake so the game cannot
    // send him to bed before DecideTask.
    for (uint8_t st : {uint8_t{native::Idle}, uint8_t{native::Roam}}) {
        World w;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 8.5f);
        v.now(23, 0);
        v.sleep_allowed = true;
        v.state() = st;
        v.decision() = st == native::Roam ? native::WantsRoam : native::WantsIdle;
        w.bind(v, wire("a:idle", Kind::Idle, {all_day(Kind::Idle)}));
        w.pre();
        v.calls.clear();
        t_marks.clear();
        w.run(v, &interrupt_pass);
        CHECK(t_answer == 0 && v.calls.empty() && v.state() == st && !t_marks.empty());
    }

    // 4. Plan whose current window is Sleep or Vanilla: a sleeper stays asleep, Inspect still reports NativeState = 8;
    // when the window later switches to an awake task before any decision, he wakes up cleanly.
    {
        Service s;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 9.0f);
        v.now(22, 0);
        v.sleep_allowed = false;  // real SleepCheck returns false when already in Sleep
        v.state() = native::Sleep;
        v.decision() = native::WantsSleep;
        s.where[7] = v.dynamic();
        s.assign(1, 7, wire("a:sched", Kind::Vanilla, {Window{1260, 360, false, 0, Kind::Sleep}, Window{360, 1260, false, 0, Kind::Idle}}));
        s.pre();
        v.calls.clear();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(count(v.calls, 'Z') == 1 && count(v.calls, 'F') == 0 && v.state() == native::Sleep);
        CHECK(has(s.inspect(7), "\"nativeState\":8"));
        // 06:00 arrives while wakeUpTime is still 09:00 and no decision has run yet: wakes for the Idle window
        v.now(6, 0);
        v.sleep_allowed = true;
        v.calls.clear();
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(t_answer == 0 && count(v.calls, 'Z') == 0 && v.calls == calls({{'F', 0}, {'S', native::FinishTask}}));
        CHECK_EQ(v.state(), native::FinishTask);
        s.pre();
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
        s.post();
        CHECK(v.state() == native::Idle && has(s.inspect(7), "\"task\":\"idle\"") && has(s.inspect(7), "\"taskState\":\"Started\""));
    }

    // 5. Server restart (Book::restore): active restored routine wakes a sleeper and starts; suspended restored routine
    // leaves Sleep to the game while still reporting live NativeState = 8.
    {
        Service s;
        Villager active(7), held(8);
        for (Villager* x : {&active, &held}) {
            x->trackers(true);
            x->hours(20.0f, 8.5f);
            x->now(7, 10);
            x->state() = native::Sleep;
            x->decision() = native::WantsSleep;
        }
        active.sleep_allowed = true;
        held.sleep_allowed = false;  // real SleepCheck returns false when already in Sleep
        s.where[7] = active.dynamic();
        s.where[8] = held.dynamic();
        uint64_t t1 = 0, t2 = 0;
        const std::string plan = wire("a:day", Kind::Idle, {all_day(Kind::Roam)});
        CHECK_EQ(s.book.restore(1, 7, plan, 5, false, "", &done, nullptr, &t1), KILN_OK);
        CHECK_EQ(s.book.restore(1, 8, plan, 6, true, "", &done, nullptr, &t2), KILN_OK);
        s.pre();
        active.calls.clear();
        held.calls.clear();
        s.world.run(active, &interrupt_pass);
        s.world.run(held, &interrupt_pass);
        s.post();
        CHECK(t_answer == 0 && count(active.calls, 'Z') == 0 && active.calls == calls({{'F', 0}, {'S', native::FinishTask}}));
        CHECK_EQ(active.state(), native::FinishTask);
        CHECK(has(s.inspect(7), "\"nativeState\":17"));
        CHECK(count(held.calls, 'Z') == 1 && count(held.calls, 'F') == 0 && held.state() == native::Sleep);
        CHECK(has(s.inspect(8), "\"assignment\":\"ManualSuspended\"") && has(s.inspect(8), "\"nativeState\":8"));
        s.pre();
        s.world.run(active, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
        s.post();
        CHECK(active.state() == native::Roam && has(s.inspect(7), "\"task\":\"roam\"") && has(s.inspect(7), "\"taskState\":\"Started\""));
    }

    // 6. Replace (Sleep plan replaced by awake plan while sleeping) and Resume (fell asleep while manually suspended):
    // both wake him cleanly and start the plan.
    {
        Service s;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 8.5f);
        v.now(23, 0);
        v.sleep_allowed = true;
        s.where[7] = v.dynamic();
        s.assign(1, 7, wire("a:sleep", Kind::Idle, {all_day(Kind::Sleep)}));
        s.pre();
        s.world.update(v);  // takes Sleep -> FindBed
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // GoToTarget
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });  // Sleep
        s.post();
        CHECK_EQ(v.state(), native::Sleep);
        // Replace with an all-day Idle plan
        s.assign(1, 7, wire("a:awake", Kind::Idle, {all_day(Kind::Idle)}));
        v.calls.clear();
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(v.calls == calls({{'F', 0}, {'S', native::FinishTask}}) && v.state() == native::FinishTask);
        s.pre();
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
        s.post();
        CHECK_EQ(v.state(), native::Idle);
        // Manual command suspends; villager later sleeps; owner Resumes -> wakes up
        v.command_state = native::Roam;
        s.pre();
        s.world.run(v, [](Villager& x) { entry_commands(x.ctx); });
        s.post();
        v.command_state = 0;
        v.state() = native::Sleep;
        uint64_t t = 0;
        CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t), KILN_OK);
        v.calls.clear();
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(v.calls == calls({{'F', 0}, {'S', native::FinishTask}}) && v.state() == native::FinishTask);
    }

    // 7. No wake/sleep loop on refused tasks (Idle fallback stays awake; Vanilla fallback sleeps once and stays asleep),
    // replacing a manually suspended routine never wakes him, and removing right after waking hands him back to the game.
    {
        // Refused GoTo (PlaceMissing) with Vanilla fallback during sleep hours: wakes once, refuses, falls back to
        // Vanilla -> game puts him back to sleep -> subsequent passes stay asleep (no wake-sleep-wake loop).
        Service s;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 9.0f);
        v.now(23, 0);
        v.state() = native::Sleep;
        v.decision() = native::WantsSleep;
        v.sleep_allowed = true;
        v.vanilla_checks_sleep = true;
        s.where[7] = v.dynamic();
        s.fixes[7] = Fix{{10, 0, 10}, 0, false, {}, 100, 1, 1, 1380, nullptr};
        s.assign(1, 7, wire("a:miss", Kind::Vanilla, {go_to("market")}));
        s.pre();
        s.world.run(v, &interrupt_pass);  // wakes Sleep -> FinishTask
        s.post();
        CHECK_EQ(v.state(), native::FinishTask);
        CHECK_EQ(s.world.engine.stats.got_up.load(), 1u);
        // FinishTask -> DecideTask -> GoTo refused (PlaceMissing), stays DecideTask
        s.pre();
        s.world.run(v, [](Villager& x) { g_engine->game.finish_state(x.ctx, 0); });
        s.post();
        CHECK_EQ(v.state(), native::DecideTask);
        CHECK(has(s.inspect(7), "\"taskState\":\"Refused\"") && has(s.inspect(7), "\"lastReason\":\"PlaceMissing\""));
        // Next DecideTask runs Vanilla fallback -> game's SleepCheck sends him back to FindBed -> Sleep
        s.pre();
        s.world.update(v);
        s.post();
        CHECK_EQ(v.state(), native::FindBed);
        v.state() = native::Sleep;
        v.sleep_allowed = false;  // already in Sleep
        for (int i = 0; i < 5; ++i) {
            v.calls.clear();
            s.pre();
            s.world.run(v, &interrupt_pass);
            s.post();
            CHECK(count(v.calls, 'Z') == 1 && count(v.calls, 'F') == 0 && v.state() == native::Sleep);
        }
        CHECK_EQ(s.world.engine.stats.got_up.load(), 1u);
    }
    {
        // Replacing a manually suspended plan while asleep does NOT wake him; removing right after waking hands him back
        // to the game's own day cleanly.
        Service s;
        Villager v(7);
        v.trackers(true);
        v.hours(20.0f, 9.0f);
        v.now(23, 0);
        v.state() = native::Sleep;
        v.decision() = native::WantsSleep;
        v.sleep_allowed = false;
        s.where[7] = v.dynamic();
        uint64_t t = 0;
        CHECK_EQ(s.book.restore(1, 7, wire("a:one", Kind::Idle, {all_day(Kind::Sleep)}), 2, true, "", &done, nullptr, &t), KILN_OK);
        s.pre();
        s.post();
        s.assign(1, 7, wire("a:two", Kind::Idle, {all_day(Kind::Idle)}));
        v.calls.clear();
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK(count(v.calls, 'Z') == 1 && count(v.calls, 'F') == 0 && v.state() == native::Sleep);
        CHECK(has(s.inspect(7), "\"assignment\":\"ManualSuspended\""));
        // Resume wakes him (Sleep -> FinishTask), then Remove before FinishTask finishes: game decides again
        CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t), KILN_OK);
        v.sleep_allowed = true;
        s.pre();
        s.world.run(v, &interrupt_pass);
        s.post();
        CHECK_EQ(v.state(), native::FinishTask);
        CHECK_EQ(s.book.remove(1, 7, &done, nullptr, &t), KILN_OK);
        v.calls.clear();
        v.sleep_allowed = false;  // real SleepCheck returns false in FinishTask
        s.pre();
        s.world.run(v, [](Villager& x) {
            interrupt_pass(x);
            g_engine->game.finish_state(x.ctx, 0);  // FinishTask -> DecideTask (vanilla)
        });
        s.post();
        CHECK(s.inspect(7).empty() && v.vanilla == 1 && v.state() == native::Idle);
    }

    // 8. Live NativeState stays current while held (plain hold, SKIP_WORKER fight/downed, REST_WORKER brain on suspended
    // routine), never leaks stale hold state when a hold yields to an active routine, and clears on despawn/respawn.
    {
        Service s;
        Villager v(7);
        v.trackers(true);
        v.state() = native::Sleep;
        s.where[7] = v.dynamic();
        s.assign(1, 7, wire("a:day", Kind::Idle, {all_day(Kind::Idle)}));
        // Hold starts before the assignment's worker ever runs: Inspect must still report live NativeState, not Invalid
        CHECK_EQ(s.book.hold(2, 7, 0), KILN_OK);
        s.pre();
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"assignment\":\"ManualSuspended\"") && has(s.inspect(7), "\"nativeState\":8"));
        // State changes under the hold (e.g. Follow walking him in Roam) -> Inspect follows live
        v.state() = native::Roam;
        s.pre();
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"nativeState\":7"));
        // SKIP_WORKER (fight/downed) still updates NativeState before skipping the worker
        CHECK_EQ(s.book.hold(2, 7, KILN_ROUTINES_HOLD_SKIP_WORKER), KILN_OK);
        v.state() = native::Idle;
        s.pre();
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"nativeState\":3"));
        // Villager leaves the world and respawns in Start: NativeState clears on departure (no stale Idle before worker runs)
        s.where.erase(7);
        s.pre();
        s.post();
        CHECK(has(s.inspect(7), "\"assignment\":\"ManualSuspended\"") && has(s.inspect(7), "\"nativeState\":0"));
        v.state() = native::Start;
        s.where[7] = v.dynamic();
        s.pre();  // before any worker runs for the new spawn
        CHECK(has(s.inspect(7), "\"nativeState\":0"));
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"nativeState\":1"));
        // Active routine while REST_WORKER brain hold yields: Inspect sees the routine's live state, not old hold state
        CHECK_EQ(s.book.hold(2, 7, KILN_ROUTINES_HOLD_REST_WORKER), KILN_OK);
        uint64_t t = 0;
        CHECK_EQ(s.book.resume(1, 7, &done, nullptr, &t), KILN_OK);
        v.state() = native::Sitting;
        s.pre();
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"assignment\":\"Assigned\"") && has(s.inspect(7), "\"nativeState\":9"));
        // Active routine despawn + respawn: PendingSpawn clears NativeState so respawn doesn't show stale Sitting
        s.where.erase(7);
        s.pre();
        s.post();
        CHECK(has(s.inspect(7), "\"assignment\":\"PendingSpawn\"") && has(s.inspect(7), "\"nativeState\":0"));
        v.state() = native::Start;
        s.where[7] = v.dynamic();
        s.pre();
        CHECK(has(s.inspect(7), "\"assignment\":\"Assigned\"") && has(s.inspect(7), "\"nativeState\":0"));
        s.world.run(v, [](Villager&) {});
        s.post();
        CHECK(has(s.inspect(7), "\"nativeState\":1"));
    }
}

void test_state() {
    test_routine_starts_from_sleep_and_reports_live_state();
    test_keep_home_holds_in_the_book();
    test_keep_home_flags_in_the_book();
    test_get_up_holds_in_the_book();
    test_no_roam_holds_in_the_book();
    test_holds_in_the_book();
    test_skip_worker_holds_in_the_book();
    test_a_hold_suspends_a_routine();
    test_holds_go_with_their_owner_and_the_world();
    test_hold_limit();
    test_one_completion_per_change();
    test_already_in_effect_and_owners();
    test_bad_arguments_and_the_owners_mod();
    test_queue_limit();
    test_revoke();
    test_world_stop();
    test_replace_closes_the_running_task();
    test_manual_suspension_in_the_book();
    test_restore();
    test_claims();
    test_no_call_after_a_revoke();
    test_resume_starts_afresh();
    test_travel_places_in_the_book();
    test_travel_arrives_only_where_the_server_has_him();
    test_travel_a_failed_walk_is_refused_before_the_next_decision();
    test_travel_teleports_unloads_and_moving_places();
    test_server_surface();
    test_travel_first_step_and_interrupted_work();
    test_travel_resume_command();
    test_travel_managed_pre();
    test_travel_freshness_and_release();
    test_jobs_settle_once();
}

void test_rest_worker() {
    test_rest_worker_rests_only_in_a_quiet_idle();
    test_rest_worker_takes_a_command_in_the_same_update();
    test_rest_worker_reads_an_odd_list_as_a_command();
    test_rest_worker_is_nothing_to_the_other_holds();
    test_rest_worker_beside_other_holds();
    test_rest_worker_yields_to_a_routine();
    test_rest_worker_ends_for_good();
    test_rest_worker_threads();
    test_driven_he_stays_at_rest();
    test_driven_he_is_let_go_in_the_step_something_wants_him();
    test_driven_what_is_sent_to_him_is_kept();
    test_driven_the_hold_ends_and_what_was_kept_is_still_his();
    test_driven_nothing_kept_outlives_him();
    test_driven_the_limit_drops_the_oldest_and_says_so_once();
    test_driven_threads();
}
