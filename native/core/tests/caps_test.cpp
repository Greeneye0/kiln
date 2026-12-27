// SPDX-License-Identifier: MIT
// Host tests of the capability registry (src/services/caps.cpp, kiln.caps v1): the report rules, subscribers, the
// core's rows from a real resolver run (the test PE of sigdisk_test.cpp), the file's JSON and its once-a-second writer.
// Run by test-caps.sh (ASan/UBSan). The owner registry, the tick hook, paths and the file write are stubs below.
#include <windows.h>  // tests/stubs/windows.h
struct EXCEPTION_POINTERS;
inline unsigned long GetCurrentProcessId() { return 4242; }
#ifndef _WIN32
#define __try try
#define __except(x) catch (...)
#endif
#define main sigdisk_helpers_main
#include "sigdisk_test.cpp"
#undef main
#include "../src/sigdb.cpp"
#include "../src/services/service.cpp"
#include "../src/gates.cpp"  // kiln_gates.g.h: test-caps.sh generates it from native/core/gates
#include "../src/sfi_release_policy.cpp"  // the release policy's rows gates.cpp adds
#include "../src/config.cpp"
#include "../src/services/caps.cpp"
#include "../src/services/client_build_cursor.cpp"  // the building cursor row asks it whether its producer is ready or bound
#include "../src/services/client_building_input.cpp"  // the building input row asks it whether its producer is bound
#include "../src/services/client_crosshair.cpp"  // the crosshair row asks it whether its producer is ready or bound
#include "../src/services/client_game_input.cpp"  // the game input row asks it whether its hooks are ready or in
#include "../src/services/client_skill_input.cpp"  // the skill input row asks it whether its path is proven, ready or in

#include <cstdarg>
#include <cctype>
#include <ctime>
#include <limits>
#ifndef _WIN32
#include <unistd.h>
#endif
#include <barrier>
#include <condition_variable>
#include <future>

// ---- stubs ----
namespace {
std::mutex t_mutex;  // the stubs' state below
std::map<KilnOwner, std::string> t_owners;
KilnOwner t_next_owner = 1;
std::atomic<uint64_t> t_version{1};
std::atomic<bool> t_tick{true}, t_lifecycle{true}, t_wait{true};
std::vector<std::string> t_errors;  // KLOG_E lines
std::vector<std::string> t_writes;  // texts write_file_atomic wrote (successful writes only)
std::vector<double> t_attempts;     // the fake clock at every call of write_file_atomic, failed ones too
int t_fail_next = 0;                // the next n calls of write_file_atomic fail (as a rename under Wine while a
                                    // reader holds the file open)
bool t_block = false;               // write_file_atomic waits until t_block is false again (a write in flight)
bool t_in_write = false;            // a write_file_atomic call is inside its wait
std::condition_variable t_write_cv;
std::vector<std::string> t_infos;   // KLOG_I / KLOG_W lines
std::filesystem::path t_last_file;
kiln::Paths t_paths;
double t_now = 0;
std::mutex t_clock_mutex;
// Each set_clock starts a new epoch; a read of the clock by another thread than main's (the writer thread: flush and
// boot_complete run on main here) marks the epoch seen. The writer reads it only under caps::g_wmutex, to measure its
// gap and to take a write, so a seen epoch tells the test that the writer looked at the time set last. The same for
// the writer's reads of the tick hook's state (refresh_tick, at the top of each of its rounds).
const std::thread::id t_main = std::this_thread::get_id();  // static initialisation runs on main's thread
uint64_t t_clock_epoch = 0, t_seen_epoch = 0;  // under t_clock_mutex
uint64_t t_tick_epoch = 0, t_tick_seen = 0;    // under t_clock_mutex
double fake_clock() {
    std::lock_guard l(t_clock_mutex);
    if (std::this_thread::get_id() != t_main) t_seen_epoch = t_clock_epoch;
    return t_now;
}
void tick_read_noted() {
    std::lock_guard l(t_clock_mutex);
    if (std::this_thread::get_id() != t_main) t_tick_seen = t_tick_epoch;
}
void set_clock(double v) {
    {
        std::lock_guard l(t_clock_mutex);
        t_now = v;
        ++t_clock_epoch;
    }
    kiln::caps::g_wcv.notify_all();  // the writer looks again (a real wake-up would come from its own timeout)
}
// The bound of a wait that must end. Generous: the shared build machine can be loaded far beyond its cores, and a
// passing wait returns as soon as its condition holds.
constexpr std::chrono::seconds kMustEnd{300};
size_t writes() {
    std::lock_guard l(t_mutex);
    return t_writes.size();
}
std::string last_write() {
    std::lock_guard l(t_mutex);
    return t_writes.empty() ? std::string() : t_writes.back();
}
}  // namespace

namespace kiln {
ImageInfo test_image;
const ImageInfo& image() { return test_image; }
double now_ms() { return 0; }
std::string to_utf8(std::wstring_view w) { return std::string(w.begin(), w.end()); }
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
const char* side_name(uint32_t side) { return side == KILN_SIDE_CLIENT ? "client" : "server"; }
const Paths& paths() { return t_paths; }
std::string utc_now() { return "2026-11-11T22:40:00Z"; }
bool write_file_atomic(const std::filesystem::path& file, std::string_view text) {
    std::unique_lock l(t_mutex);
    t_attempts.push_back(fake_clock());
    if (t_block) {
        t_in_write = true;
        t_write_cv.notify_all();
        t_write_cv.wait(l, [] { return !t_block; });
        t_in_write = false;
    }
    if (t_fail_next > 0) {
        --t_fail_next;
        return false;
    }
    t_writes.emplace_back(text);
    t_last_file = file;
    return true;
}
namespace log {
void set_level(int) {}
void writef(int level, const char*, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    std::lock_guard l(t_mutex);
    (level == KILN_LOG_ERROR ? t_errors : t_infos).emplace_back(b);
}
}  // namespace log
namespace reg {
std::string owner_name(KilnOwner owner) {
    if (owner == 0) return "kiln";
    std::lock_guard l(t_mutex);
    const auto it = t_owners.find(owner);
    return it == t_owners.end() ? "(revoked)" : it->second;
}
bool owner_alive(KilnOwner owner) {
    if (owner == 0) return true;
    std::lock_guard l(t_mutex);
    return t_owners.count(owner) != 0;
}
uint64_t version() { return t_version.load(); }
}  // namespace reg
namespace tick {
bool installed() {
    tick_read_noted();
    return t_tick;
}
bool lifecycle() { return t_lifecycle; }
bool waits_jobs() { return t_wait; }
StopDrain stop_drain(uint32_t kind) { return stop_drain_of(kind, image().side, t_tick, t_lifecycle, t_wait); }
}  // namespace tick
namespace crash {
int filter(EXCEPTION_POINTERS*, Capture*, unsigned long*) { return 1; }
void report(const Capture&, const char*, const void*) {}
}  // namespace crash
}  // namespace kiln

// In-core services the core rows are built from (besides kiln.caps itself).
namespace {
const KilnServiceHeader kFakeTable{sizeof(KilnServiceHeader), 3};
bool init_yes() { return true; }
bool init_no() { return false; }
}  // namespace
KILN_SERVICE(fakeok, "kiln.fakeok", 3, &kFakeTable, &init_yes);
KILN_SERVICE(fakeno, "kiln.fakeno", 2, &kFakeTable, &init_no);
KILN_SERVICE(fakehooks, "kiln.hooks", 2, &kFakeTable, &init_yes);
KILN_SERVICE(fakeclient, "kiln.client", 1, &kFakeTable, &init_yes);
KILN_SERVICE(fakecrosshair, "kiln.client.crosshair", 1, &kFakeTable, &init_yes);
KILN_SERVICE(fakegameinput, "kiln.client.game_input", 1, &kFakeTable, &init_yes);
KILN_SERVICE(fakeskillinput, "kiln.client.skill_input", 1, &kFakeTable, &init_yes);
KILN_SERVICE(fakebuildcursor, "kiln.client.build_cursor", 1, &kFakeTable, &init_yes);
// a client-only in-core service (KILN_SERVICE_ON, since 0.2.0-dev.32.17) whose init says no, as kiln.ui.values on a server
KILN_SERVICE_ON(fakeui, "kiln.fakeui", 1, &kFakeTable, &init_no, ::kiln::svc::kClientSide);

namespace {
namespace caps = kiln::caps;
const KilnCapsApi* T = caps::table();

KilnOwner owner(const std::string& name) {
    std::lock_guard l(t_mutex);
    const KilnOwner o = t_next_owner++;
    t_owners[o] = name;
    return o;
}
// The owner goes from the owner registry only (as native_mods.cpp and early_plugins.cpp revoke): the net must see it.
void kill(KilnOwner o) {
    {
        std::lock_guard l(t_mutex);
        t_owners.erase(o);
    }
    ++t_version;
}
// The owner goes the way api_owner_revoke does it.
void revoke(KilnOwner o) {
    kill(o);
    caps::owner_gone(o);
}

void reset() {
    std::lock_guard l(caps::g_mutex);
    caps::g_names.clear();
    caps::g_session.clear();
    caps::g_owner_reports.clear();
    caps::g_dll_failed.clear();
    caps::g_fragment_rows.clear();
    for (auto& s : caps::g_subs) s->live = false;
    caps::g_subs.clear();
    caps::g_generation = 1;
    caps::g_order.clear();
    caps::g_order_gen = 0;
    caps::g_rows_built = false;
    caps::g_gates_built = false;
    caps::g_hooks = false;
    caps::g_verified = false;
    caps::g_safe_idle.clear();
    caps::g_feature_names.clear();
    caps::g_reg_checked = 0;
    caps::g_exit_kept = false;  // exit_begins() (exit_keeps_rows): once per process, here once per test
    caps::g_exit_rows.clear();
    caps::g_exit_began = false;
    caps::g_exit_plugins = false;
}

KilnStr ks(const std::string& s) { return KilnStr{s.data(), s.size()}; }

KilnResult rep(KilnOwner o, const std::string& name, uint32_t state, uint32_t reason, const std::string& text = "") {
    return T->report(o, ks(name), state, reason, ks(text));
}

struct Got {
    KilnResult rc = KILN_ERR_INTERNAL;
    uint32_t state = 99, reason = 99, flags = 99;
    std::string name, text, source;
};
Got get(const std::string& name) {
    KilnCapRow r{};
    r.size = sizeof r;
    Got g;
    g.rc = T->find(ks(name), &r);
    if (g.rc != KILN_OK) return g;
    g.state = r.state;
    g.reason = r.reason;
    g.flags = r.flags;
    g.name.assign(r.name.ptr, r.name.len);
    g.text.assign(r.text.ptr, r.text.len);
    g.source.assign(r.source.ptr, r.source.len);
    return g;
}
bool is(const std::string& name, uint32_t state, uint32_t reason) {
    const Got g = get(name);
    return g.rc == KILN_OK && g.state == state && g.reason == reason;
}

// A subscriber that records every change it gets.
struct Seen {
    std::mutex m;
    std::vector<std::tuple<std::string, uint32_t, uint32_t, std::string>> events;  // name, change, state, text
    size_t size() {
        std::lock_guard l(m);
        return events.size();
    }
    std::set<std::string> names() {
        std::lock_guard l(m);
        std::set<std::string> out;
        for (const auto& e : events) out.insert(std::get<0>(e));
        return out;
    }
};
void KILN_CALL record_change(const KilnCapRow* row, uint32_t change, void* user) {
    auto* s = static_cast<Seen*>(user);
    std::lock_guard l(s->m);
    s->events.emplace_back(std::string(row->name.ptr, row->name.len), change, row->state,
                           std::string(row->text.ptr, row->text.len));
}

constexpr uint32_t A = KILN_CAP_AVAILABLE, U = KILN_CAP_UNAVAILABLE, P = KILN_CAP_PENDING;

void rules() {
    reset();
    const KilnOwner a = owner("mod:a"), b = owner("mod:b"), c = owner("mod:c");
    Seen seen;
    KilnHandle h = 0;
    const KilnOwner watcher = owner("host");
    CHECK(T->subscribe(watcher, &record_change, &seen, &h) == KILN_OK && (h & caps::kHandleTag),
          "subscribe: a handle of kiln.caps' own");
    CHECK(T->generation() == 1 && T->count() == 0, "generation: starts at 1 with no rows");

    // worst report wins
    CHECK(rep(a, "x.one", A, KILN_CAP_REASON_NONE) == KILN_OK && is("x.one", A, KILN_CAP_REASON_NONE) &&
              get("x.one").source == "mod:a" && T->generation() == 2,
          "report: a new row, source is the owner's name, one change");
    CHECK(rep(b, "x.one", U, KILN_CAP_REASON_POLICY, "b says off") == KILN_OK && is("x.one", U, KILN_CAP_REASON_POLICY) &&
              get("x.one").text == "b says off" && get("x.one").source == "mod:b",
          "worst wins: unavailable over available");
    CHECK(rep(a, "x.one", P, KILN_CAP_REASON_SESSION, "waits") == KILN_OK && is("x.one", U, KILN_CAP_REASON_POLICY) &&
              get("x.one").flags == KILN_CAP_FLAG_SESSION,
          "worst wins: unavailable over pending; the name is flagged session at once");
    revoke(b);
    CHECK(is("x.one", P, KILN_CAP_REASON_SESSION) && get("x.one").text == "waits", "owner gone: the next worst shows");
    CHECK(rep(a, "x.one", A, KILN_CAP_REASON_NONE, "v2") == KILN_OK && is("x.one", A, KILN_CAP_REASON_NONE) &&
              get("x.one").flags == KILN_CAP_FLAG_SESSION,
          "replace: the owner's own report is replaced; the session flag stays");
    const size_t before = seen.size();
    kill(a);  // the net: a is gone from the owner registry, nobody told kiln.caps
    CHECK(get("x.one").rc == KILN_ERR_NOT_FOUND && T->count() == 0, "net: a dead owner's reports go; no report, no row");
    CHECK(seen.size() == before + 1 && std::get<1>(seen.events.back()) == KILN_CAP_CHANGE_REMOVED &&
              std::get<3>(seen.events.back()) == "v2",
          "removed: one REMOVED change carrying what the row said last");
    CHECK(rep(c, "x.one", A, KILN_CAP_REASON_NONE) == KILN_OK && get("x.one").flags == KILN_CAP_FLAG_SESSION,
          "session flag: sticky for the process, also after the row was removed and came back");

    // ties
    const KilnOwner d = owner("mod:d"), e = owner("mod:e");
    rep(d, "t.tie", U, KILN_CAP_REASON_FAULTED, "d first");
    rep(e, "t.tie", U, KILN_CAP_REASON_POLICY, "e second");
    CHECK(get("t.tie").text == "d first", "ties: among equals the oldest report shows");
    rep(d, "t.tie", U, KILN_CAP_REASON_FAULTED, "d again");
    CHECK(get("t.tie").text == "d again", "ties: an owner that replaces its report keeps its place");
    rep(d, "kiln.yy", U, KILN_CAP_REASON_POLICY, "older, from a mod");
    caps::service_dll("kiln-yy.dll", "failed", "LoadLibrary failed (126)");
    CHECK(get("kiln.yy").source == "core" && get("kiln.yy").reason == KILN_CAP_REASON_SERVICE_MISSING,
          "ties: among equals the core's report shows, even when a mod's is older");
    CHECK(rep(d, "kiln.yy", P, KILN_CAP_REASON_SESSION) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, "kiln.yy", U, KILN_CAP_REASON_FAULTED) == KILN_OK && get("kiln.yy").flags == 0,
          "core names are static: pending refused (and no session flag), unavailable allowed");
    for (const char* row : {"events.death", "events.pickup", "events.build.pieces"}) {
        caps::op([&](std::vector<caps::Event>& ev) {
            caps::set_core_locked(row, caps::kFeature, A, KILN_CAP_REASON_NONE, "resolved", "sigdb", 0, ev);
            return KILN_OK;
        });
        CHECK(rep(d, row, P, KILN_CAP_REASON_SESSION, "wait for Pre") == KILN_OK &&
              is(row, P, KILN_CAP_REASON_SESSION), "decision hook row can wait for safe installation");
        CHECK(rep(d, row, A, KILN_CAP_REASON_NONE) == KILN_OK && is(row, A, KILN_CAP_REASON_NONE),
              "decision hook row becomes available after installation");
    }
    rep(d, "t.pend", P, KILN_CAP_REASON_SESSION);
    rep(e, "t.pend", A, KILN_CAP_REASON_NONE);
    CHECK(is("t.pend", P, KILN_CAP_REASON_SESSION), "worst wins: pending over available");

    // no change, no event
    const uint64_t g0 = T->generation();
    const size_t n0 = seen.size();
    CHECK(rep(d, "t.tie", U, KILN_CAP_REASON_FAULTED, "d again") == KILN_OK && T->generation() == g0 && seen.size() == n0,
          "no change: the same report again raises nothing and keeps the generation");
    CHECK(rep(e, "t.tie", U, KILN_CAP_REASON_POLICY, "e changed its mind") == KILN_OK && T->generation() == g0 &&
              seen.size() == n0,
          "no change: a report under the shown one raises nothing");
    rep(d, "t.tie", U, KILN_CAP_REASON_FAULTED, "d third");
    CHECK(T->generation() == g0 + 1 && seen.size() == n0 + 1, "generation: one visible change, one step");

    // limits
    const KilnOwner f = owner("mod:f");
    bool all = true;
    for (uint32_t i = 0; i < KILN_CAP_OWNER_MAX; ++i) all = all && rep(f, "f.n" + std::to_string(i), A, 0) == KILN_OK;
    CHECK(all && rep(f, "f.over", A, 0) == KILN_ERR_UNAVAILABLE && get("f.over").rc == KILN_ERR_NOT_FOUND,
          "limits: KILN_CAP_OWNER_MAX reports per owner, the next new name refused");
    CHECK(rep(f, "f.n0", U, KILN_CAP_REASON_FAULTED) == KILN_OK && rep(d, "f.over", A, 0) == KILN_OK,
          "limits: replacing a held report is fine; the limit is per owner");
    const std::string euro = "\xE2\x82\xAC";
    rep(d, "t.text", U, KILN_CAP_REASON_POLICY, std::string(KILN_CAP_TEXT_MAX - 1, 'a') + euro);
    const std::string cut1 = get("t.text").text;
    rep(d, "t.text", U, KILN_CAP_REASON_POLICY, std::string(KILN_CAP_TEXT_MAX - 3, 'a') + euro + "zz");
    const std::string cut2 = get("t.text").text;
    rep(d, "t.text", U, KILN_CAP_REASON_POLICY, std::string(KILN_CAP_TEXT_MAX + 100, 'b'));
    const std::string cut3 = get("t.text").text;
    CHECK(cut1 == std::string(KILN_CAP_TEXT_MAX - 1, 'a') && cut2 == std::string(KILN_CAP_TEXT_MAX - 3, 'a') + euro &&
              cut3 == std::string(KILN_CAP_TEXT_MAX, 'b'),
          "limits: text cut at KILN_CAP_TEXT_MAX on a UTF-8 boundary (%zu, %zu, %zu bytes)", cut1.size(), cut2.size(),
          cut3.size());

    // bad arguments
    const std::string long_name(KILN_CAP_NAME_MAX + 1, 'n');
    CHECK(rep(d, "", A, 0) == KILN_ERR_INVALID_ARGUMENT && rep(d, "has space", A, 0) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, "uml\xC3\xA4ut", A, 0) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, long_name, A, 0) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, std::string(KILN_CAP_NAME_MAX, 'n'), A, 0) == KILN_OK &&
              rep(d, "Ok.name/with-all_09", A, 0) == KILN_OK,
          "bad arguments: names are 1 to 96 bytes of [A-Za-z0-9._/-]");
    CHECK(T->report(d, KilnStr{nullptr, 3}, A, 0, KilnStr{}) == KILN_ERR_INVALID_ARGUMENT &&
              T->report(d, ks("t.null"), U, KILN_CAP_REASON_POLICY, KilnStr{nullptr, 2}) == KILN_ERR_INVALID_ARGUMENT &&
              T->report(d, ks("t.null"), U, KILN_CAP_REASON_POLICY, KilnStr{nullptr, 0}) == KILN_OK,
          "bad arguments: a null pointer with a length; a null empty text is fine");
    CHECK(rep(d, "t.bad", 3, KILN_CAP_REASON_POLICY) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, "t.bad", U, KILN_CAP_REASON_NONE) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, "t.bad", A, KILN_CAP_REASON_POLICY) == KILN_ERR_INVALID_ARGUMENT &&
              rep(d, "t.bad", U, KILN_CAP_REASON_UNKNOWN) == KILN_ERR_INVALID_ARGUMENT &&
              rep(0, "t.bad", U, KILN_CAP_REASON_POLICY) == KILN_ERR_INVALID_ARGUMENT &&
              rep(b, "t.bad", U, KILN_CAP_REASON_POLICY) == KILN_ERR_REVOKED && get("t.bad").rc == KILN_ERR_NOT_FOUND,
          "bad arguments: state, NONE exactly with available, UNKNOWN, owner 0; a revoked owner");
    CHECK(rep(d, "t.future", U, 14, "a newer code") == KILN_OK && is("t.future", U, 14),
          "an unnamed reason after RESERVED is kept for newer callers");
    KilnCapRow small{};
    small.size = sizeof(KilnCapRow) - 1;
    KilnCapRow out{};
    out.size = sizeof out;
    out.state = 77;
    CHECK(T->find(ks("t.tie"), nullptr) == KILN_ERR_INVALID_ARGUMENT && T->find(ks("t.tie"), &small) == KILN_ERR_INVALID_ARGUMENT &&
              T->at(0, nullptr) == KILN_ERR_INVALID_ARGUMENT && T->at(0, &small) == KILN_ERR_INVALID_ARGUMENT &&
              T->find(ks("no.such"), &out) == KILN_ERR_NOT_FOUND && out.state == 77 &&
              T->at(T->count(), &out) == KILN_ERR_NOT_FOUND,
          "bad arguments: at/find check out and its size; NOT_FOUND leaves out alone; at past the end");

    // sorted walk
    for (const char* n : {"b.z", "B.a", "a.m", "_x", "-y", "9.n", "a/b", "a.mm"}) rep(e, n, A, 0);
    const uint64_t g1 = T->generation();
    const uint32_t count = T->count();
    std::vector<std::string> names;
    for (uint32_t i = 0; i < count; ++i) {
        KilnCapRow r{};
        r.size = sizeof r;
        if (T->at(i, &r) == KILN_OK) names.emplace_back(r.name.ptr, r.name.len);
    }
    bool sorted = names.size() == count && T->generation() == g1;
    for (size_t i = 1; i < names.size(); ++i) sorted = sorted && names[i - 1] < names[i];
    CHECK(sorted && std::find(names.begin(), names.end(), "-y") < std::find(names.begin(), names.end(), "B.a") &&
              std::find(names.begin(), names.end(), "B.a") < std::find(names.begin(), names.end(), "_x") &&
              std::find(names.begin(), names.end(), "_x") < std::find(names.begin(), names.end(), "a.m"),
          "walk: count/at give every row, sorted by name in byte order (%zu rows)", names.size());

    // strings per thread
    KilnCapRow mine{};
    mine.size = sizeof mine;
    T->find(ks("a.m"), &mine);
    std::promise<void> read, done;
    std::string other;
    std::thread t([&] {
        KilnCapRow r{};
        r.size = sizeof r;
        T->find(ks("b.z"), &r);
        other.assign(r.name.ptr, r.name.len);
        read.set_value();
        done.get_future().wait();
        other += std::string("|") + std::string(r.name.ptr, r.name.len);  // still its own row
    });
    read.get_future().wait();
    const std::string here(mine.name.ptr, mine.name.len);
    done.set_value();
    t.join();
    CHECK(here == "a.m" && other == "b.z|b.z", "strings: at/find copy into storage of the calling thread");
    KilnCapRow again{};
    again.size = sizeof again;
    T->find(ks("b.z"), &again);
    CHECK(std::string(mine.name.ptr, mine.name.len) == "b.z", "strings: valid until the same thread's next at/find");
    T->unsubscribe(h);
}

// Subscribers that call back into the registry, faulting subscribers, owners going.
struct Reentrant {
    std::atomic<int> calls{0};
    std::atomic<bool> found{false};
    KilnOwner owner = 0;
};
void KILN_CALL reenter(const KilnCapRow* row, uint32_t change, void* user) {
    auto* r = static_cast<Reentrant*>(user);
    ++r->calls;
    const std::string name(row->name.ptr, row->name.len);
    if (change == KILN_CAP_CHANGE_SET && name == "s.one") {
        r->found = get("s.one").rc == KILN_OK;                         // find() from inside: no deadlock
        rep(r->owner, "s.echo", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "from a subscriber");  // report() too
    }
}
void KILN_CALL throws(const KilnCapRow*, uint32_t, void*) { throw std::runtime_error("subscriber fault"); }

void subscribers() {
    reset();
    const KilnOwner m = owner("mod:m"), host = owner("host"), bad = owner("mod:bad"), gone = owner("mod:gone"),
                    net = owner("mod:net");
    Reentrant r;
    r.owner = m;
    Seen ok, of_gone, of_net;
    KilnHandle hr = 0, hb = 0, hg = 0, hn = 0, ho = 0;
    CHECK(T->subscribe(0, &record_change, &ok, &ho) == KILN_ERR_INVALID_ARGUMENT &&
              T->subscribe(host, nullptr, &ok, &ho) == KILN_ERR_INVALID_ARGUMENT,
          "subscribe: owner 0 and a null function refused");
    const KilnOwner dead = owner("mod:dead");
    kill(dead);
    CHECK(T->subscribe(dead, &record_change, &ok, &ho) == KILN_ERR_REVOKED, "subscribe: a revoked owner refused");
    T->subscribe(host, &reenter, &r, &hr);
    T->subscribe(bad, &throws, nullptr, &hb);
    T->subscribe(gone, &record_change, &of_gone, &hg);
    T->subscribe(net, &record_change, &of_net, &hn);
    T->subscribe(host, &record_change, &ok, &ho);
    CHECK(rep(m, "s.one", KILN_CAP_AVAILABLE, 0) == KILN_OK && r.found && is("s.echo", U, KILN_CAP_REASON_FAULTED),
          "subscribers: called outside the lock, find and report from inside work");
    CHECK(ok.size() == 2 && std::get<0>(ok.events[0]) == "s.echo" && std::get<0>(ok.events[1]) == "s.one",
          "subscribers: the change a subscriber caused reaches the others too (%zu changes)", ok.size());
    bool logged = false;
    {
        std::lock_guard l(t_mutex);
        for (const auto& line : t_errors) logged = logged || line.find("mod:bad") != std::string::npos;
    }
    CHECK(logged && T->unsubscribe(hb) == KILN_ERR_NOT_FOUND, "subscribers: one that faults is removed and logged");
    revoke(gone);
    kill(net);
    const size_t gone_seen = of_gone.size(), net_seen = of_net.size();
    rep(m, "s.two", KILN_CAP_AVAILABLE, 0);
    CHECK(of_gone.size() == gone_seen && of_net.size() == net_seen && ok.size() == 3,
          "subscribers: removed with their owner (revoke and the net)");
    CHECK(T->unsubscribe(hg) == KILN_ERR_NOT_FOUND && T->unsubscribe(hn) == KILN_ERR_NOT_FOUND,
          "subscribers: an owner's handles go with it");
    CHECK(T->unsubscribe(ho) == KILN_OK && T->unsubscribe(ho) == KILN_ERR_NOT_FOUND && T->unsubscribe(0) == KILN_ERR_NOT_FOUND,
          "unsubscribe: once");
    rep(m, "s.three", KILN_CAP_AVAILABLE, 0);
    CHECK(ok.size() == 3, "unsubscribe: no call after it");
    T->unsubscribe(hr);
}

void KILN_CALL nested_read(const KilnCapRow*, uint32_t, void* user) {
    auto* calls = static_cast<int*>(user);
    ++*calls;
    get("bb.nested");
    KilnCapRow row{};
    row.size = sizeof row;
    T->at(1, &row);
}

void reentrant_read_strings() {
    for (bool by_index : {false, true}) {
        reset();
        const KilnOwner host = owner("host"), dead = owner("dead");
        rep(host, "aa.outer", U, KILN_CAP_REASON_POLICY, "outer reason");
        rep(host, "bb.nested", A, 0, "nested");
        rep(dead, "zz.dead", A, 0);
        int calls = 0;
        KilnHandle h = 0;
        T->subscribe(host, &nested_read, &calls, &h);
        kill(dead);  // the outer read itself must prune and deliver, before returning its row
        KilnCapRow row{};
        row.size = sizeof row;
        const auto rc = by_index ? T->at(0, &row) : T->find(ks("aa.outer"), &row);
        CHECK(rc == KILN_OK && calls == 1 && std::string(row.name.ptr, row.name.len) == "aa.outer" &&
                  std::string(row.text.ptr, row.text.len) == "outer reason" &&
                  std::string(row.source.ptr, row.source.len) == "host" && row.state == U,
              "strings: outer %s survives subscriber at/find during its own change delivery", by_index ? "at" : "find");
        T->unsubscribe(h);
    }
}

void write(const std::filesystem::path& file, const char* text) {
    std::ofstream o(file);
    o << text;
}

// The test PE "loaded" at another base (sigdb_runtime_test.cpp's Loaded).
struct Loaded {
    TestPe pe;
    std::vector<uint8_t> live;
    Loaded() : live(0x3040, 0) {
        pe::FileText ft;
        std::string err;
        if (!pe::parse_file_text(pe.file.data(), pe.file.size(), ft, err)) std::abort();
        std::vector<uint8_t> text(ft.text_vsize, 0);
        std::memcpy(text.data(), pe.file.data() + ft.text_raw, ft.file_bytes());
        pe::relocate_text(text.data(), text.size(), ft, reinterpret_cast<uintptr_t>(live.data()));
        std::memcpy(live.data() + ft.text_rva, text.data(), text.size());
        auto& img = kiln::test_image;
        img = {};
        img.base = reinterpret_cast<uintptr_t>(live.data());
        img.size = ft.size_of_image;
        img.text = live.data() + ft.text_rva;
        img.text_size = ft.text_vsize;
        img.timestamp = ft.timestamp;
        img.file = pe.file.data();
        img.file_size = pe.file.size();
        img.sha256 = std::string(64, 'a');
        sigdb::g_code = {};
    }
};

// Definitions over the test PE: `root` is the function at kFunc, `tail` its last bytes with a constant.
const char* kDefs = R"({"format":1,
  "symbols":{
    "root":{"find":[{"pattern":"%ROOT%"}]},
    "tail":{"find":[{"pattern":"8B 81 {field:d32} C3"}]}
  },
  "features":{
    "items.fuel":{"symbols":["root"]},
    "net.kick":{"symbols":["tail"],"constants":["field"]},
    "tick":{"symbols":["tail"]},
    "tick.wait_jobs":{"symbols":["tail"]},
    "world.lifecycle":{"symbols":["tail"]}
  }})";

void resolve_with(const std::filesystem::path& dir, const std::string& root_pattern) {
    std::string defs = kDefs;
    defs.replace(defs.find("%ROOT%"), 6, root_pattern);
    const auto file = dir / "caps-server.json";
    write(file, defs.c_str());
    sigdb::g_core = sigdb::Resolver();
    CHECK(sigdb::load_and_resolve(file), "resolver: the definitions load");
    std::filesystem::remove(file);
}

void core_rows(const std::filesystem::path& dir) {
    Loaded x;
    kiln::svc::init_all();
    t_tick = t_lifecycle = true;

    // the brief's check: one symbol's pattern broken, the feature names it, the others stay available
    reset();
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    caps::core_rows(true, true, "");
    CHECK(get("kiln.internal.original-code").rc == KILN_OK && get("kiln.internal.original-code").state == KILN_CAP_AVAILABLE,
          "private service lookup has an honest capability row");
    bool all = true;
    for (const char* f : {"items.fuel", "net.kick", "tick", "tick.wait_jobs", "world.lifecycle"})
        all = all && is(f, A, KILN_CAP_REASON_NONE) && get(f).source == "sigdb";
    CHECK(all, "features: a resolver run with every symbol found gives every feature available, source sigdb");
    CHECK(is("hooks.read_original", A, 0) && is("hooks.code_state", A, 0),
          "hooks inspection: verified file and running service publish both static rows");
    const bool from_disk = sigdb::code().disk;
    sigdb::g_code.view.disk = false;
    caps::core_rows(true, true, "");
    CHECK(is("hooks.read_original", U, KILN_CAP_REASON_SYMBOL_MISSING) && is("hooks.code_state", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
              get("hooks.code_state").text == "verified executable file code unavailable; live fallback is not original code",
          "hooks inspection: on sigdb's live-code fallback both rows are unavailable, symbol-missing (never faulted)");
    sigdb::g_code.view.disk = from_disk;
    kiln_service_fakehooks.available = false;
    caps::core_rows(true, true, "");
    CHECK(is("hooks.read_original", U, KILN_CAP_REASON_SERVICE_MISSING), "hooks inspection: missing service refuses");
    kiln_service_fakehooks.available = true;
    caps::core_rows(false, false, "test idle");
    CHECK(is("hooks.code_state", U, KILN_CAP_REASON_POLICY), "hooks inspection: safe idle policy refuses");
    static const kiln::gates::Gate inspection_gate[] = {
        {"hooks.code_state", "hooks-code", kiln::gates::kBoth}, {nullptr, nullptr, 0}};
    kiln::gates::use_list_for_tests(inspection_gate);
    kiln::gates::configure(KILN_SIDE_SERVER, false, {});
    reset();
    caps::core_rows(true, true, "");
    CHECK(is("hooks.code_state", U, KILN_CAP_REASON_POLICY) && is("hooks.read_original", A, 0),
          "hooks inspection: central hold overrides support without holding the other member");
    static const kiln::gates::Gate no_inspection_gate[] = {{nullptr, nullptr, 0}};
    kiln::gates::use_list_for_tests(no_inspection_gate);
    kiln::gates::configure(KILN_SIDE_SERVER, false, {});
    reset();
    caps::core_rows(true, true, "");
    // kiln.client's building input: the client only, kiln.client running, its producer bound
    {
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        kiln::building_input::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        kiln::building_input::bound(&why);
        CHECK(is("client.building_input", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.building_input").text == why &&
                  get("client.building_input").source == "core",
              "building input: no producer bound on this build: unavailable, symbol-missing, with the producer's reason");
        static const kiln::building_input::Layout layout{760, 936, 500, 160, 0, 1, 2, 3, 4, 5, 7, 40, 872};
        // the lazy producer: ready (an installer waits for the first request, nothing hooked) reads available
        kiln::building_input::set_installer(
            +[](kiln::building_input::Layout* l, const char**) { *l = layout; return kiln::building_input::Install::Bound; });
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", A, 0) &&
                  get("client.building_input").text.find("hooked at the first request") != std::string::npos,
              "building input: a ready producer on the client: available, hooked at the first request (%s)",
              get("client.building_input").text.c_str());
        // bound later (the first request's install): the row follows at the next registry call, no rebuild
        kiln::building_input::bind(&layout);
        CHECK(is("client.building_input", A, 0) &&
                  get("client.building_input").text == "the input producer is bound to this game build",
              "building input: bound after the rows were built: the row follows (%s)", get("client.building_input").text.c_str());
        // a first install that failed for good, through a submit after the rows were built: the row follows, faulted
        // (its hook could not be installed, not a symbol this build lacks), with the installer's reason
        kiln::building_input::reset_for_tests();
        kiln::building_input::set_installer(+[](kiln::building_input::Layout*, const char** why) {
            *why = "the test install failed";
            return kiln::building_input::Install::Failed;
        });
        caps::core_rows(true, true, "");
        {
            KilnBuildingInput undo{};
            undo.size = sizeof undo;
            undo.action = KILN_BUILDING_ACTION_UNDO;
            undo.player = 1;
            uint32_t id = 0;
            const kiln::building_input::Env env{true, true, true, 1, nullptr};
            CHECK(kiln::building_input::submit(env, 1, 0, &undo, &id) == KILN_ERR_UNAVAILABLE && id == 0,
                  "building input: a first submit whose install fails answers unavailable");
        }
        CHECK(is("client.building_input", U, KILN_CAP_REASON_FAULTED) &&
                  get("client.building_input").text == "the test install failed",
              "building input: a failed first install after the rows were built: unavailable, faulted, with its reason (%s)",
              get("client.building_input").text.c_str());
        kiln::building_input::bind(&layout);
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", A, 0), "building input: a bound producer on the client: available");
        kiln_service_fakeclient.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", U, KILN_CAP_REASON_SERVICE_MISSING), "building input: kiln.client missing refuses");
        kiln_service_fakeclient.available = true;
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.building_input", U, KILN_CAP_REASON_POLICY) && get("client.building_input").text == "not started in safe idle: test idle",
              "building input: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", U, KILN_CAP_REASON_WRONG_SIDE), "building input: a dedicated server says wrong side");
        // the binder's reason (client.cpp: held, no local player, hooking failed) is the row's text while unbound
        kiln::test_image.side = KILN_SIDE_CLIENT;
        kiln::building_input::bind(nullptr);
        kiln::building_input::unbound_reason("hooking the local input observation point failed (kiln.log says why)");
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.building_input").text == "hooking the local input observation point failed (kiln.log says why)",
              "building input: unbound, the row says the binder's reason");
        // held by a client gate row (the compiled list no longer holds it; the mechanism stays): the gate's row is what
        // a reader sees, bound or not; kiln.json "preview" naming it lifts it
        static const kiln::gates::Gate building_gate[] = {
            {"client.building_input", "building-input.select, building-input.joined", kiln::gates::kClient}, {nullptr, nullptr, 0}};
        kiln::gates::use_list_for_tests(building_gate);
        kiln::gates::configure(KILN_SIDE_CLIENT, false, {});
        kiln::building_input::bind(&layout);
        reset();
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", U, KILN_CAP_REASON_POLICY) &&
                  get("client.building_input").text.find("building-input.joined") != std::string::npos &&
                  kiln_caps_held(T, ks("client.building_input")) == 1,
              "building input: held by the client gate even with a bound producer (%s)", get("client.building_input").text.c_str());
        kiln::gates::configure(KILN_SIDE_CLIENT, false, {"client.building_input"});
        reset();
        caps::core_rows(true, true, "");
        CHECK(is("client.building_input", A, 0) && kiln_caps_held(T, ks("client.building_input")) == 0,
              "building input: preview naming it lifts the hold");
        kiln::gates::configure(KILN_SIDE_SERVER, false, {});
        CHECK(!kiln::gates::is_held("client.building_input"), "building input: the gate holds it on the client only");
        kiln::gates::use_list_for_tests(nullptr);  // the compiled list: since the hold was lifted it holds it nowhere
        kiln::gates::configure(KILN_SIDE_CLIENT, false, {});
        CHECK(!kiln::gates::is_held("client.building_input"), "building input: the compiled list does not hold it on the client");
        kiln::gates::configure(KILN_SIDE_SERVER, false, {});
        CHECK(!kiln::gates::is_held("client.building_input"), "building input: nor on a dedicated server");
        kiln::gates::use_list_for_tests(no_inspection_gate);
        kiln::gates::configure(KILN_SIDE_SERVER, false, {});
        kiln::building_input::reset_for_tests();
        kiln::test_image.side = side;
        reset();
        caps::core_rows(true, true, "");
    }
    // kiln.client.crosshair: the client only, its service running, its producer ready (hooked at the first read) or
    // bound; a failed first install is faulted; the producer's reason is the row's text while unbound
    {
        namespace ch = kiln::crosshair;
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        ch::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        ch::usable(&why, nullptr);
        CHECK(is("client.crosshair", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.crosshair").text == why &&
                  get("client.crosshair").source == "core",
              "crosshair: no verified trace on this build: unavailable, symbol-missing, with the producer's reason (%s)",
              get("client.crosshair").text.c_str());
        ch::set_installer(+[](uint32_t* hit, const char**) { *hit = 0xa90; return ch::Install::Bound; });
        CHECK(is("client.crosshair", A, 0) && get("client.crosshair").text.find("hooked at the first read") != std::string::npos,
              "crosshair: a ready producer reads available, hooked at the first read, without a rebuild (%s)",
              get("client.crosshair").text.c_str());
        KilnCrosshairHit hit{};
        hit.size = sizeof hit;
        uint32_t reason = 0;
        CHECK(ch::get({true, true, 0}, &hit, &reason) == KILN_OK && reason == KILN_CROSSHAIR_REASON_NO_SAMPLE,
              "crosshair: the first read installs and answers no sample");
        CHECK(is("client.crosshair", A, 0) && get("client.crosshair").text == "the game's crosshair trace is hooked",
              "crosshair: hooked after the rows were built: the row follows (%s)", get("client.crosshair").text.c_str());
        ch::reset_for_tests();
        ch::set_installer(+[](uint32_t*, const char** w) { *w = "the test install failed"; return ch::Install::Failed; });
        caps::core_rows(true, true, "");
        CHECK(ch::get({true, true, 0}, &hit, &reason) == KILN_ERR_UNAVAILABLE, "crosshair: a failed first install refuses the read");
        CHECK(is("client.crosshair", U, KILN_CAP_REASON_FAULTED) && get("client.crosshair").text == "the test install failed",
              "crosshair: a failed first install: unavailable, faulted, with its reason (%s)", get("client.crosshair").text.c_str());
        ch::reset_for_tests();
        ch::bind(0xa90);
        kiln_service_fakecrosshair.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.crosshair", U, KILN_CAP_REASON_SERVICE_MISSING), "crosshair: kiln.client.crosshair missing refuses");
        kiln_service_fakecrosshair.available = true;
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.crosshair", U, KILN_CAP_REASON_POLICY) && get("client.crosshair").text == "not started in safe idle: test idle",
              "crosshair: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.crosshair", U, KILN_CAP_REASON_WRONG_SIDE), "crosshair: a dedicated server says wrong side");
        kiln::test_image.side = KILN_SIDE_CLIENT;
        ch::reset_for_tests();
        ch::unbound_reason("held by the client gate until its guided client checks pass");
        caps::core_rows(true, true, "");
        CHECK(is("client.crosshair", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.crosshair").text == "held by the client gate until its guided client checks pass",
              "crosshair: unbound, the row says the binder's reason");
        ch::reset_for_tests();
        kiln::test_image.side = side;
        reset();
        caps::core_rows(true, true, "");
    }
    // kiln.client.game_input: the client only, its service running, its hooks ready (installed at the first use) or in;
    // a failed first install is faulted; the producer's reason is the row's text while unbound
    {
        namespace gi = kiln::game_input;
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        gi::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        gi::usable(&why, nullptr);
        CHECK(is("client.game_input", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.game_input").text == why &&
                  get("client.game_input").source == "core",
              "game input: no verified sites on this build: unavailable, symbol-missing, with the producer's reason (%s)",
              get("client.game_input").text.c_str());
        gi::set_installer(+[](gi::Layout*, const char**) { return gi::Install::Bound; });
        CHECK(is("client.game_input", A, 0) && get("client.game_input").text.find("hooked at the first use") != std::string::npos,
              "game input: ready hooks read available, hooked at the first use, without a rebuild (%s)",
              get("client.game_input").text.c_str());
        KilnGameInputSample sample{};
        sample.size = sizeof sample;
        uint32_t reason = 0;
        CHECK(gi::last({true, true, 0, nullptr}, &sample, &reason) == KILN_OK && reason == KILN_GAME_INPUT_REASON_NO_SAMPLE,
              "game input: the first read installs and answers no sample");
        CHECK(is("client.game_input", A, 0) &&
                  get("client.game_input").text == "the game's local input writer and input message are hooked",
              "game input: hooked after the rows were built: the row follows (%s)", get("client.game_input").text.c_str());
        gi::reset_for_tests();
        gi::set_installer(+[](gi::Layout*, const char** w) { *w = "the test install failed"; return gi::Install::Failed; });
        caps::core_rows(true, true, "");
        CHECK(gi::last({true, true, 0, nullptr}, &sample, &reason) == KILN_ERR_UNAVAILABLE,
              "game input: a failed first install refuses the read");
        CHECK(is("client.game_input", U, KILN_CAP_REASON_FAULTED) && get("client.game_input").text == "the test install failed",
              "game input: a failed first install: unavailable, faulted, with its reason (%s)",
              get("client.game_input").text.c_str());
        gi::reset_for_tests();
        gi::set_installer(+[](gi::Layout*, const char**) { return gi::Install::Bound; });
        kiln_service_fakegameinput.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.game_input", U, KILN_CAP_REASON_SERVICE_MISSING), "game input: kiln.client.game_input missing refuses");
        kiln_service_fakegameinput.available = true;
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.game_input", U, KILN_CAP_REASON_POLICY) &&
                  get("client.game_input").text == "not started in safe idle: test idle",
              "game input: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.game_input", U, KILN_CAP_REASON_WRONG_SIDE), "game input: a dedicated server says wrong side");
        gi::reset_for_tests();
        kiln::test_image.side = side;
        reset();
    }
    // client.actionbar_hold (v2): client.game_input, and sigdb client.actionbar_input readied by the service, checked
    // against the reflection at the first use; it follows the same producer generation, and only it turns off
    {
        namespace gi = kiln::game_input;
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        gi::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        gi::usable(&why, nullptr);
        CHECK(is("client.actionbar_hold", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.actionbar_hold").text == why &&
                  get("client.actionbar_hold").source == "core",
              "action bar: no game input on this build: game input's reason (%s)", get("client.actionbar_hold").text.c_str());
        gi::set_installer(+[](gi::Layout* l, const char**) { l->actionbar = 0x5ac; return gi::Install::Bound; });
        CHECK(is("client.game_input", A, 0) && is("client.actionbar_hold", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.actionbar_hold").text.find("client.actionbar_input") != std::string::npos,
              "action bar: game input ready, no sigdb client.actionbar_input: only the hold is off (%s)",
              get("client.actionbar_hold").text.c_str());
        gi::actionbar_unbound(nullptr);
        CHECK(is("client.actionbar_hold", A, 0) &&
                  get("client.actionbar_hold").text.find("at the first use") != std::string::npos,
              "action bar: its sigdb part ready: available, checked at the first use (%s)",
              get("client.actionbar_hold").text.c_str());
        KilnGameInputSample sample{};
        sample.size = sizeof sample;
        gi::last({true, true, 0, nullptr}, &sample, nullptr);
        CHECK(is("client.actionbar_hold", A, 0) &&
                  get("client.actionbar_hold").text.find("checked and held") != std::string::npos,
              "action bar: installed with its offset: the row follows (%s)", get("client.actionbar_hold").text.c_str());
        gi::reset_for_tests();
        gi::actionbar_unbound(nullptr);
        gi::set_installer(+[](gi::Layout* l, const char**) {
            l->actionbar = 0;
            gi::actionbar_refused("the capture is not the reflection (a test)");
            return gi::Install::Bound;
        });
        caps::core_rows(true, true, "");
        gi::last({true, true, 0, nullptr}, &sample, nullptr);
        CHECK(is("client.game_input", A, 0) && is("client.actionbar_hold", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.actionbar_hold").text == "the capture is not the reflection (a test)",
              "action bar: the first use's check refuses: only the hold is off, with its reason (%s)",
              get("client.actionbar_hold").text.c_str());
        gi::reset_for_tests();
        gi::actionbar_unbound(nullptr);
        gi::set_installer(+[](gi::Layout*, const char** w) { *w = "the test install failed"; return gi::Install::Failed; });
        caps::core_rows(true, true, "");
        gi::last({true, true, 0, nullptr}, &sample, nullptr);
        CHECK(is("client.actionbar_hold", U, KILN_CAP_REASON_FAULTED) &&
                  get("client.actionbar_hold").text == "the test install failed",
              "action bar: a failed game input install: faulted (%s)", get("client.actionbar_hold").text.c_str());
        kiln_service_fakegameinput.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.actionbar_hold", U, KILN_CAP_REASON_SERVICE_MISSING), "action bar: kiln.client.game_input missing");
        kiln_service_fakegameinput.available = true;
        // client.actionbar_page_hold (since 1.0): the hold's page swap, a row of its own; the hold works without it
        gi::reset_for_tests();
        gi::actionbar_unbound(nullptr);
        gi::set_installer(+[](gi::Layout* l, const char**) { l->actionbar = 0x5ac; return gi::Install::Bound; });
        caps::core_rows(true, true, "");
        CHECK(is("client.actionbar_hold", A, 0) && is("client.actionbar_page_hold", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.actionbar_page_hold").text.find("page can still change") != std::string::npos &&
                  get("client.actionbar_page_hold").text.find("client.actionbar_page") != std::string::npos,
              "action bar page: no sigdb client.actionbar_page: only the page is not held (%s)",
              get("client.actionbar_page_hold").text.c_str());
        gi::swap_unbound(nullptr);
        caps::core_rows(true, true, "");
        CHECK(is("client.actionbar_page_hold", A, 0) &&
                  get("client.actionbar_page_hold").text.find("at the first action-bar hold") != std::string::npos,
              "action bar page: ready, hooked at the first hold (%s)", get("client.actionbar_page_hold").text.c_str());
        gi::set_swap_installer(+[](const char**) { return gi::Install::Bound; });
        KilnGameInputHold bar{sizeof(KilnGameInputHold), KILN_GAME_HOLD_ACTIONBAR, 0, 0};
        KilnHandle h = 0;
        CHECK(gi::hold({true, true, 0, nullptr}, 7, &bar, &h) == KILN_OK, "action bar page: the hold");
        CHECK(is("client.actionbar_page_hold", A, 0) &&
                  get("client.actionbar_page_hold").text.find("is hooked") != std::string::npos,
              "action bar page: hooked (%s)", get("client.actionbar_page_hold").text.c_str());
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.actionbar_hold", U, KILN_CAP_REASON_POLICY), "action bar: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.actionbar_hold", U, KILN_CAP_REASON_WRONG_SIDE), "action bar: a dedicated server says wrong side");
        gi::reset_for_tests();
        kiln::test_image.side = side;
        reset();
    }
    // client.game_input_stick (v3, since 0.2.0-dev.33.18): client.game_input, and sigdb client.movement_input readied by the
    // service, checked against the reflection at the first use; it follows the same producer generation, and only it turns
    // off (the action bar's row is not touched)
    {
        namespace gi = kiln::game_input;
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        gi::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        gi::usable(&why, nullptr);
        CHECK(is("client.game_input_stick", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.game_input_stick").text == why &&
                  get("client.game_input_stick").source == "core",
              "stick: no game input on this build: game input's reason (%s)", get("client.game_input_stick").text.c_str());
        gi::set_installer(+[](gi::Layout* l, const char**) { l->stick = 0x2b8; return gi::Install::Bound; });
        CHECK(is("client.game_input", A, 0) && is("client.game_input_stick", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.game_input_stick").text.find("client.movement_input") != std::string::npos,
              "stick: game input ready, no sigdb client.movement_input: only the stick is off (%s)",
              get("client.game_input_stick").text.c_str());
        gi::stick_unbound(nullptr);
        CHECK(is("client.game_input_stick", A, 0) &&
                  get("client.game_input_stick").text.find("at the first use") != std::string::npos,
              "stick: its sigdb part ready: available, checked at the first use (%s)",
              get("client.game_input_stick").text.c_str());
        KilnGameInputSample sample{};
        sample.size = sizeof sample;
        gi::last({true, true, 0, nullptr}, &sample, nullptr);
        CHECK(is("client.game_input_stick", A, 0) &&
                  get("client.game_input_stick").text.find("written by plays") != std::string::npos,
              "stick: installed with its offset: the row follows (%s)", get("client.game_input_stick").text.c_str());
        gi::reset_for_tests();
        gi::stick_unbound(nullptr);
        gi::actionbar_unbound(nullptr);
        gi::set_installer(+[](gi::Layout* l, const char**) {
            l->actionbar = 0x5ac;
            l->stick = 0;
            gi::stick_refused("the stick's capture is not the reflection (a test)");
            return gi::Install::Bound;
        });
        caps::core_rows(true, true, "");
        gi::last({true, true, 0, nullptr}, &sample, nullptr);
        CHECK(is("client.game_input", A, 0) && is("client.actionbar_hold", A, 0) &&
                  is("client.game_input_stick", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.game_input_stick").text == "the stick's capture is not the reflection (a test)",
              "stick: the first use's check refuses: only the stick is off, with its reason (%s)",
              get("client.game_input_stick").text.c_str());
        gi::reset_for_tests();
        gi::stick_unbound(nullptr);
        gi::set_installer(+[](gi::Layout*, const char** w) { *w = "the test install failed"; return gi::Install::Failed; });
        caps::core_rows(true, true, "");
        gi::last({true, true, 0, nullptr}, &sample, nullptr);
        CHECK(is("client.game_input_stick", U, KILN_CAP_REASON_FAULTED) &&
                  get("client.game_input_stick").text == "the test install failed",
              "stick: a failed game input install: faulted (%s)", get("client.game_input_stick").text.c_str());
        kiln_service_fakegameinput.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.game_input_stick", U, KILN_CAP_REASON_SERVICE_MISSING), "stick: kiln.client.game_input missing");
        kiln_service_fakegameinput.available = true;
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.game_input_stick", U, KILN_CAP_REASON_POLICY), "stick: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.game_input_stick", U, KILN_CAP_REASON_WRONG_SIDE), "stick: a dedicated server says wrong side");
        gi::reset_for_tests();
        kiln::test_image.side = side;
        reset();
    }
    // kiln.client.skill_input: the client only, its service running, this build's path proven (ready, hooked at the first
    // request) or in; a failed first install is faulted; the producer's reason is the row's text while unproven
    {
        namespace si = kiln::skill_input;
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        si::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        si::usable(&why, nullptr);
        CHECK(is("client.skill_input", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.skill_input").text == why &&
                  get("client.skill_input").source == "core",
              "skill input: no proven path on this build: unavailable, symbol-missing, with the producer's reason (%s)",
              get("client.skill_input").text.c_str());
        si::set_installer(+[](si::Layout* l, const char**) { *l = si::Layout{1544, 0x178, 0x17c, 0x17d, 0x180}; return si::Install::Bound; });
        CHECK(is("client.skill_input", A, 0) && get("client.skill_input").text.find("hooked at the first request") != std::string::npos,
              "skill input: a proven path reads available, hooked at the first request, without a rebuild (%s)",
              get("client.skill_input").text.c_str());
        KilnSkillInputRequest q{sizeof q, KILN_SKILL_INPUT_UNLOCK, 5, 0};
        uint32_t id = 0;
        CHECK(si::submit({true, true, true, 3, nullptr}, 7, 0, &q, &id) == KILN_OK && id, "skill input: the first submit installs and queues");
        CHECK(is("client.skill_input", A, 0) && get("client.skill_input").text.find("is hooked") != std::string::npos,
              "skill input: installed after the rows were built: the row follows (%s)", get("client.skill_input").text.c_str());
        si::remote_session(true);
        CHECK(is("client.skill_input", U, KILN_CAP_REASON_SESSION) &&
                  get("client.skill_input").text.find("acknowledgement") != std::string::npos,
              "skill input: a joined session is unavailable with the missing-acknowledgement reason");
        si::remote_session(false);
        CHECK(is("client.skill_input", A, 0), "skill input: leaving the joined session restores the hosted path");
        si::reset_for_tests();
        si::set_installer(+[](si::Layout*, const char** w) { *w = "the test install failed"; return si::Install::Failed; });
        caps::core_rows(true, true, "");
        CHECK(si::submit({true, true, true, 3, nullptr}, 7, 0, &q, &id) == KILN_ERR_UNAVAILABLE, "skill input: a failed first install refuses the submit");
        CHECK(is("client.skill_input", U, KILN_CAP_REASON_FAULTED) && get("client.skill_input").text == "the test install failed",
              "skill input: a failed first install: unavailable, faulted, with its reason (%s)", get("client.skill_input").text.c_str());
        si::reset_for_tests();
        si::set_installer(+[](si::Layout*, const char**) { return si::Install::Bound; });
        kiln_service_fakeskillinput.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.skill_input", U, KILN_CAP_REASON_SERVICE_MISSING), "skill input: kiln.client.skill_input missing refuses");
        kiln_service_fakeskillinput.available = true;
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.skill_input", U, KILN_CAP_REASON_POLICY) && get("client.skill_input").text == "not started in safe idle: test idle",
              "skill input: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.skill_input", U, KILN_CAP_REASON_WRONG_SIDE), "skill input: a dedicated server says wrong side");
        si::reset_for_tests();
        kiln::test_image.side = side;
        reset();
        caps::core_rows(true, true, "");
    }
    // kiln.client.build_cursor: the client only, its service running, its producer ready (hooked at the first begin) or
    // bound; a failed first install is faulted; the producer's reason is the row's text while unbound
    {
        namespace bc = kiln::build_cursor;
        const uint32_t side = kiln::test_image.side;
        kiln::test_image.side = KILN_SIDE_CLIENT;
        bc::reset_for_tests();
        caps::core_rows(true, true, "");
        const char* why = nullptr;
        bc::usable(&why, nullptr);
        CHECK(is("client.build_cursor", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("client.build_cursor").text == why &&
                  get("client.build_cursor").source == "core",
              "build cursor: no verified query on this build: unavailable, symbol-missing, with the producer's reason (%s)",
              get("client.build_cursor").text.c_str());
        bc::set_installer(+[](bc::Layout* l, const char**) {
            bc::make_layout(0x390, 0x28, 0x18, 0x3b8, 0x3b4, l);
            return bc::Install::Bound;
        });
        CHECK(is("client.build_cursor", A, 0) &&
                  get("client.build_cursor").text.find("hooked at the first begin") != std::string::npos,
              "build cursor: a ready producer reads available, hooked at the first begin, without a rebuild (%s)",
              get("client.build_cursor").text.c_str());
        bc::session_live(3);
        uint64_t session = 0;
        CHECK(bc::begin({true, true, true, 3}, 7, &session) == KILN_OK && session, "build cursor: the first begin installs");
        CHECK(is("client.build_cursor", A, 0) && get("client.build_cursor").text == "the building cursor's query is hooked",
              "build cursor: hooked after the rows were built: the row follows (%s)", get("client.build_cursor").text.c_str());
        bc::reset_for_tests();
        bc::set_installer(+[](bc::Layout*, const char** w) { *w = "the test install failed"; return bc::Install::Failed; });
        caps::core_rows(true, true, "");
        bc::session_live(3);
        CHECK(bc::begin({true, true, true, 3}, 7, &session) == KILN_ERR_UNAVAILABLE,
              "build cursor: a failed first install refuses the begin");
        CHECK(is("client.build_cursor", U, KILN_CAP_REASON_FAULTED) && get("client.build_cursor").text == "the test install failed",
              "build cursor: a failed first install: unavailable, faulted, with its reason (%s)",
              get("client.build_cursor").text.c_str());
        bc::reset_for_tests();
        bc::set_installer(+[](bc::Layout*, const char**) { return bc::Install::Bound; });
        kiln_service_fakebuildcursor.available = false;
        caps::core_rows(true, true, "");
        CHECK(is("client.build_cursor", U, KILN_CAP_REASON_SERVICE_MISSING),
              "build cursor: kiln.client.build_cursor missing refuses");
        kiln_service_fakebuildcursor.available = true;
        caps::core_rows(false, false, "test idle");
        CHECK(is("client.build_cursor", U, KILN_CAP_REASON_POLICY) &&
                  get("client.build_cursor").text == "not started in safe idle: test idle",
              "build cursor: safe idle says policy");
        kiln::test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        CHECK(is("client.build_cursor", U, KILN_CAP_REASON_WRONG_SIDE), "build cursor: a dedicated server says wrong side");
        kiln::test_image.side = KILN_SIDE_CLIENT;
        bc::reset_for_tests();
        bc::unbound_reason("held by the client gate until its guided client checks pass");
        caps::core_rows(true, true, "");
        CHECK(is("client.build_cursor", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("client.build_cursor").text == "held by the client gate until its guided client checks pass",
              "build cursor: unbound, the row says the binder's reason");
        bc::reset_for_tests();
        kiln::test_image.side = side;
        reset();
        caps::core_rows(true, true, "");
    }
    // kiln.tasks' pool: tasks.pool follows the pool's health (read at every registry call, outside the pool's locks)
    {
        static std::atomic<int> health{0};
        CHECK(is("tasks.pool", U, KILN_CAP_REASON_SERVICE_MISSING) && get("tasks.pool").source == "core",
              "tasks.pool: no pool source (kiln.tasks did not start): unavailable, service-missing, source core");
        caps::tasks_pool_source(+[] { return health.load(); });
        CHECK(is("tasks.pool", U, KILN_CAP_REASON_FAULTED), "tasks.pool: every worker start failed: unavailable, faulted");
        health = 1;
        CHECK(is("tasks.pool", A, 0), "tasks.pool: a retried start succeeded: the row becomes available on its own");
        health = 0;
        CHECK(is("tasks.pool", U, KILN_CAP_REASON_FAULTED), "tasks.pool: every worker lost again: unavailable");
        health = 1;
        caps::core_rows(false, false, "test idle");
        CHECK(is("tasks.pool", U, KILN_CAP_REASON_POLICY), "tasks.pool: safe idle: policy");
        caps::tasks_pool_source(nullptr);
    }
    reset();
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E9");  // E8 -> E9: no match on this build
    caps::core_rows(true, true, "");
    const Got fuel = get("items.fuel");
    CHECK(fuel.rc == KILN_OK && fuel.state == U && fuel.reason == KILN_CAP_REASON_SYMBOL_MISSING &&
              fuel.text == "symbol root: root.find[0]: 0 matches" && !sigdb::feature("items.fuel"),
          "features: a broken pattern makes its feature unavailable, naming the symbol (%s)", fuel.text.c_str());
    CHECK(is("net.kick", A, 0) && is("tick", A, 0) && is("world.lifecycle", A, 0),
          "features: the other features stay available");

    // the hooks behind tick* and world.lifecycle
    reset();
    t_tick = false;
    t_lifecycle = false;
    caps::core_rows(true, true, "");
    CHECK(is("tick", U, KILN_CAP_REASON_FAULTED) && is("tick.wait_jobs", U, KILN_CAP_REASON_FAULTED) &&
              get("tick").text.find("tick hook") != std::string::npos && is("world.lifecycle", U, KILN_CAP_REASON_FAULTED) &&
              get("world.lifecycle").text.find("WorldDestroy") != std::string::npos && is("net.kick", A, 0),
          "features: tick* without the tick hook, world.lifecycle without the destroy hook: faulted");
    reset();
    t_tick = t_lifecycle = true;
    caps::core_rows(true, true, "");
    Seen seen;
    KilnHandle h = 0;
    T->subscribe(owner("host"), &record_change, &seen, &h);
    t_tick = false;  // the hook faults at run time
    CHECK(is("tick", U, KILN_CAP_REASON_FAULTED) && is("tick.wait_jobs", U, KILN_CAP_REASON_FAULTED) && seen.size() == 3 &&
              (seen.names() == std::set<std::string>{"tick", "tick.wait_jobs", "world.stop_drain.server"}),
          "features: a tick hook that faults later shows at the next read, with a change each (the server's stop_drain row "
          "follows)");
    t_lifecycle = false;
    caps::feature_off("world.lifecycle");  // KilnApi.feature answered false
    CHECK(caps::g_names.find("world.lifecycle")->second.last.reason == KILN_CAP_REASON_FAULTED,
          "features: KilnApi.feature() answering false corrects the row");
    T->unsubscribe(h);
    t_tick = t_lifecycle = true;

    // world.stop_drain.<kind> (since 0.2.0-dev.29): what the core guarantees about a world kind's jobs when it dispatches
    // the world's STOPPING (tick_drain.h): drained by the engine, a bounded wait only, no stop at all, or no such world.
    {
        const uint32_t side = test_image.side;
        test_image.side = KILN_SIDE_SERVER;
        reset();
        resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
        t_tick = t_lifecycle = t_wait = true;
        caps::core_rows(true, true, "");
        CHECK(is("world.stop_drain.server", A, 0) && get("world.stop_drain.server").text.find("WaitWorldJobs") != std::string::npos &&
                  is("world.stop_drain.client", U, KILN_CAP_REASON_WRONG_SIDE) &&
                  is("world.stop_drain.prediction", U, KILN_CAP_REASON_WRONG_SIDE),
              "stop_drain: a dedicated server's world is drained by the engine; no client or prediction world there");
        test_image.side = KILN_SIDE_CLIENT;
        reset();
        caps::core_rows(true, true, "");
        CHECK(is("world.stop_drain.server", A, 0) && is("world.stop_drain.client", A, 0) &&
                  is("world.stop_drain.prediction", A, 0) &&
                  get("world.stop_drain.client").text.find("WaitWorldJobs") != std::string::npos &&
                  get("world.stop_drain.prediction").text.find("stops with the client world") != std::string::npos,
              "stop_drain: in a client every kind is drained by the engine (the prediction world with the client world)");
        t_wait = false;
        reset();
        caps::core_rows(true, true, "");
        CHECK(is("world.stop_drain.server", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  is("world.stop_drain.client", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
                  get("world.stop_drain.client").text.rfind("bounded wait only", 0) == 0,
              "stop_drain: without WaitWorldJobs every kind has a bounded wait only, and says so");
        t_wait = true;
        reset();
        caps::core_rows(true, true, "");
        t_lifecycle = false;  // the destroy hook faults at run time: no STOPPING at all from now on
        CHECK(is("world.stop_drain.client", U, KILN_CAP_REASON_FAULTED) &&
                  get("world.stop_drain.client").text.rfind("no world stop is seen", 0) == 0 &&
                  is("world.stop_drain.server", U, KILN_CAP_REASON_FAULTED),
              "stop_drain: a hook that faults later turns every kind's row to faulted at the next read");
        t_lifecycle = true;
        reset();
        caps::core_rows(false, false, "idle for the test");
        CHECK(is("world.stop_drain.server", U, KILN_CAP_REASON_POLICY), "stop_drain: in safe idle the row says policy");
        test_image.side = side;
    }

    // safe idle: every feature says policy, with boot's sentence
    reset();
    const std::string idle = "build " + std::string(64, 'a') + " is not verified (no record) and policy is verified-only";
    const auto services = dir / "kiln" / "services";
    std::filesystem::remove_all(dir / "kiln");
    std::filesystem::create_directories(services);
    write(services / "kiln-items.dll", "");
    write(services / "Kiln-Chat.DLL", "");
    write(services / "readme.txt", "");
    t_paths.kiln = dir / "kiln";
    t_paths.state = dir / "kiln" / "state";
    caps::core_rows(false, false, idle);
    t_tick = false;  // no refresh in safe idle
    all = true;
    for (const char* f : {"items.fuel", "net.kick", "tick", "world.lifecycle"})
        all = all && is(f, U, KILN_CAP_REASON_POLICY) && get(f).text == idle;
    t_tick = true;
    CHECK(all, "safe idle: every feature unavailable, policy, with the safe-idle sentence");
    CHECK(is("kiln.caps", A, 0) && get("kiln.caps").text == "v1" && is("kiln.fakeok", U, KILN_CAP_REASON_POLICY) &&
              is("kiln.fakeno", U, KILN_CAP_REASON_POLICY),
          "safe idle: kiln.caps answers, the other in-core services say policy");
    CHECK(is("kiln.items", U, KILN_CAP_REASON_POLICY) && get("kiln.items").text == "kiln-items.dll is not loaded in safe idle: " + idle &&
              is("kiln.chat", U, KILN_CAP_REASON_POLICY) && get("kiln.readme").rc == KILN_ERR_NOT_FOUND,
          "safe idle: a row for each DLL in kiln/services");
    std::filesystem::remove_all(dir / "kiln");

    // in-core services with hooks on
    reset();
    caps::core_rows(true, true, "");
    CHECK(is("kiln.fakeok", A, 0) && get("kiln.fakeok").text == "v3" && get("kiln.fakeok").source == "core" &&
              is("kiln.caps", A, 0),
          "services: an in-core service that started is available with its version");
    const Got no = get("kiln.fakeno");
    CHECK(no.state == U && no.reason == KILN_CAP_REASON_SERVICE_MISSING && no.text.find("init") != std::string::npos &&
              no.text.find("kiln.log") != std::string::npos,
          "services: one whose init said no is service-missing and points at kiln.log (%s)", no.text.c_str());
    // Since 0.2.0-dev.32.17: a service's own side data. One that serves the game client only and did not start on a
    // dedicated server is no gap there (wrong-side); in the game client its "no" still is one.
    {
        const uint32_t side = test_image.side;
        test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(true, true, "");
        const Got ui = get("kiln.fakeui");
        CHECK(ui.state == U && ui.reason == KILN_CAP_REASON_WRONG_SIDE && ui.source == "core" &&
                  ui.text == "service kiln.fakeui v1 serves the game client only: not started on a dedicated server",
              "services: a client-only one that did not start on a dedicated server is wrong-side (%s)", ui.text.c_str());
        CHECK(is("kiln.fakeno", U, KILN_CAP_REASON_SERVICE_MISSING) && is("kiln.fakeok", A, 0),
              "services: on a server the others keep their rows (a both-sides service that said no is a gap)");
        test_image.side = KILN_SIDE_CLIENT;
        caps::core_rows(true, true, "");
        CHECK(is("kiln.fakeui", U, KILN_CAP_REASON_SERVICE_MISSING) &&
                  get("kiln.fakeui").text.find("did not start (its init said no)") != std::string::npos,
              "services: in the game client a client-only service that said no is service-missing");
        test_image.side = KILN_SIDE_SERVER;
        caps::core_rows(false, false, "idle for the test");
        CHECK(is("kiln.fakeui", U, KILN_CAP_REASON_POLICY), "services: in safe idle a client-only one says policy, as before");
        test_image.side = side;
        caps::core_rows(true, true, "");
    }

    // services a DLL published, and service DLLs that did not make it
    const KilnOwner pub = owner("service:kiln-items.dll");
    caps::service_published(pub, "kiln.items", 3);
    CHECK(is("kiln.items", A, 0) && get("kiln.items").text == "v3" && get("kiln.items").source == "service:kiln-items.dll",
          "published: available, its version, source the publisher");
    CHECK(rep(owner("mod:x"), "kiln.items", P, KILN_CAP_REASON_SESSION) == KILN_ERR_INVALID_ARGUMENT,
          "published: a core name, pending refused");
    caps::service_dll("kiln-items.dll", "failed", "kiln_plugin_main faulted (0xc0000005)");  // record() before revoke
    CHECK(is("kiln.items", A, 0), "published: a DLL failure of the same name waits while the publisher lives");
    revoke(pub);
    const Got items = get("kiln.items");
    CHECK(items.state == U && items.reason == KILN_CAP_REASON_FAULTED &&
              items.text == "kiln-items.dll failed: kiln_plugin_main faulted (0xc0000005)" && items.source == "core",
          "service DLL: a fault shows once its publisher is revoked (%s)", items.text.c_str());
    caps::service_dll("kiln-chat.dll", "skipped", "kiln_plugin_main returned 3 (unavailable)");
    caps::service_dll("kiln-net.dll", "failed", "LoadLibrary failed (126)");
    caps::service_dll("kiln-ok.dll", "loaded", "");
    CHECK(is("kiln.chat", U, KILN_CAP_REASON_SERVICE_MISSING) &&
              get("kiln.chat").text == "kiln-chat.dll skipped: kiln_plugin_main returned 3 (unavailable); kiln.log says why" &&
              is("kiln.net", U, KILN_CAP_REASON_SERVICE_MISSING) && get("kiln.ok").rc == KILN_ERR_NOT_FOUND,
          "service DLL: skipped and failed ones are service-missing; a loaded one gets no row from record()");
    caps::service_published(owner("plugin:x.dll"), "kiln.fakeok", 9);
    CHECK(get("kiln.fakeok").text == "v3", "published: an in-core service of the same name wins, as in api_service");
    const KilnOwner late = owner("plugin:late.dll");
    kill(late);
    caps::service_published(late, "late.svc", 1);
    CHECK(get("late.svc").rc == KILN_ERR_NOT_FOUND, "published: nothing for an owner that is gone already");
    const KilnOwner p2 = owner("plugin:p2.dll");
    caps::service_published(p2, "p2.svc", 1);
    kill(p2);
    CHECK(get("p2.svc").rc == KILN_ERR_NOT_FOUND, "published: the row goes with its publisher (the net)");
    // Since 0.2.0-dev.32.17: a service DLL's manifest (kiln_service_manifest). A client-only DLL that answered unavailable
    // on a dedicated server: its row and the rows of the tables it publishes are wrong-side, not service-missing.
    {
        const uint32_t side = test_image.side;
        test_image.side = KILN_SIDE_SERVER;
        const std::string ui = R"({"format":1,"sides":["client"],"services":["kiln.ui","kiln.render","kiln.fakeok","kiln.ui.theme"]})";
        CHECK(caps::service_dll_other_side("kiln-ui.dll", ui), "manifest: a client-only DLL on a server is reported other-side");
        CHECK(is("kiln.ui", U, KILN_CAP_REASON_WRONG_SIDE) && get("kiln.ui").source == "core" &&
                  get("kiln.ui").text == "kiln-ui.dll serves the game client only (its manifest): not started on a dedicated server" &&
                  is("kiln.render", U, KILN_CAP_REASON_WRONG_SIDE) &&
                  get("kiln.render").text == "kiln.render comes from kiln-ui.dll, which serves the game client only: not here on a dedicated server" &&
                  is("kiln.ui.theme", U, KILN_CAP_REASON_WRONG_SIDE),
              "manifest: the DLL's row and each table it publishes are wrong-side (%s / %s)", get("kiln.ui").text.c_str(),
              get("kiln.render").text.c_str());
        CHECK(is("kiln.fakeok", A, 0) && get("kiln.fakeok").text == "v3", "manifest: an in-core service of a listed name keeps its row");
        caps::service_internal_refused("kiln-ui.dll", "stamp mismatch");
        CHECK(is("kiln.ui.internal", U, KILN_CAP_REASON_SERVICE_OLDER),
              "manifest: the separate stamp-mismatch gap is not hidden by client-only metadata");
        for (const uint32_t reason : {KILN_CAP_REASON_SYMBOL_MISSING, KILN_CAP_REASON_POLICY, KILN_CAP_REASON_FAULTED}) {
            caps::op([&](std::vector<caps::Event>& ev) {
                caps::set_core_locked("t.real_gap", caps::kFeature, U, reason, "real failure", "sigdb", 0, ev);
                return 0;
            });
            caps::service_dll_other_side("kiln-claims.dll",
                R"({"format":1,"sides":["client"],"services":["t.real_gap"]})");
            CHECK(is("t.real_gap", U, reason) && get("t.real_gap").text == "real failure",
                  "manifest: real symbol, policy and fault rows keep their reason (%u)", reason);
        }
        // a table someone else publishes later is there; when its publisher goes, the wrong-side row shows again
        const KilnOwner other = owner("service:kiln-other.dll");
        caps::service_published(other, "kiln.render", 7);
        CHECK(is("kiln.render", A, 0) && get("kiln.render").text == "v7", "manifest: a later publisher of a listed table wins");
        revoke(other);
        CHECK(is("kiln.render", U, KILN_CAP_REASON_WRONG_SIDE), "manifest: once that publisher is gone, the row is wrong-side again");
        // a managed lookup's report (Services.Missed: "is not here") never hides the core's wrong-side row
        rep(owner("host"), "kiln.ui.theme", U, KILN_CAP_REASON_SERVICE_MISSING, "kiln.ui.theme is not here (Kiln.Api needs v1)");
        CHECK(is("kiln.ui.theme", U, KILN_CAP_REASON_WRONG_SIDE) && get("kiln.ui.theme").source == "core",
              "manifest: a host's service-missing report of the same name does not hide the core's wrong-side row");
        bool none = true;
        for (const char* bad : {"", "{", "[]", R"({"sides":["client"]})", R"({"format":2,"sides":["client"]})",
                                R"({"format":"1","sides":["client"]})", R"({"format":1})", R"({"format":1,"sides":[]})",
                                R"({"format":1,"sides":["moon"]})", R"({"format":1,"sides":["client","client"]})",
                                R"({"format":1,"sides":"client"})", R"({"format":1,"sides":["client"],"services":"kiln.x"})",
                                R"({"format":1,"sides":["client"],"services":["bad name"]})",
                                R"({"format":1,"sides":["client"],"services":[3]})"})
            none = none && !caps::service_dll_other_side("kiln-bad.dll", bad);
        CHECK(none && get("kiln.bad").rc == KILN_ERR_NOT_FOUND,
              "manifest: no manifest, or one that is not format 1 with known sides and capability names: no row from it");
        CHECK(!caps::service_dll_other_side("kiln-both.dll", R"({"format":1,"sides":["server","client"]})") &&
                  !caps::service_dll_other_side("kiln-srv.dll", R"({"format":1,"sides":["server"],"services":["kiln.srv"]})") &&
                  get("kiln.both").rc == KILN_ERR_NOT_FOUND && get("kiln.srv").rc == KILN_ERR_NOT_FOUND,
              "manifest: one that names this side leaves the row to service_dll (off by its config: a gap)");
        CHECK(caps::service_dll_other_side("kiln-quiet.dll", R"({"format":1,"sides":["client"]})") &&
                  is("kiln.quiet", U, KILN_CAP_REASON_WRONG_SIDE),
              "manifest: \"services\" may be left out (the DLL's own row only)");
        test_image.side = KILN_SIDE_CLIENT;
        CHECK(!caps::service_dll_other_side("kiln-ui2.dll", ui) && get("kiln.ui2").rc == KILN_ERR_NOT_FOUND,
              "manifest: in the game client a client DLL that answered unavailable is not other-side");
        CHECK(caps::service_dll_other_side("kiln-srvonly.dll", R"({"format":1,"sides":["server"]})") &&
                  is("kiln.srvonly", U, KILN_CAP_REASON_WRONG_SIDE) &&
                  get("kiln.srvonly").text == "kiln-srvonly.dll serves dedicated servers only (its manifest): not started in the game client",
              "manifest: the reverse, a server-only DLL in the game client (%s)", get("kiln.srvonly").text.c_str());
        test_image.side = side;
    }
    CHECK(caps::dll_row_name("kiln-items.dll") == "kiln.items" && caps::dll_row_name("MyService.DLL") == "kiln.myservice" &&
              caps::dll_row_name("kiln-a b.dll") == "kiln.a_b" && caps::dll_row_name("kiln-.dll").empty(),
          "service DLL: row names from file names");
    sigdb::g_core = sigdb::Resolver();
}

// kiln.net's Steam peer-to-peer messages row: the core says why in safe idle and when kiln-net.dll did
// not start; otherwise kiln-net.dll reports it (pending until Steam is resolved, then available).
void steam_messages_row(const std::filesystem::path& dir) {
    reset();
    t_paths.kiln = dir / "kiln-none";
    caps::core_rows(false, false, "test idle");
    CHECK(is("net.steam_messages", U, KILN_CAP_REASON_POLICY) &&
              get("net.steam_messages").text == "not started in safe idle: test idle" &&
              get("net.steam_messages").source == "core",
          "steam messages: safe idle is policy, with the reason (%s)", get("net.steam_messages").text.c_str());
    reset();
    caps::core_rows(true, true, "");
    CHECK(get("net.steam_messages").rc == KILN_ERR_NOT_FOUND, "steam messages: hooks on, no core row (kiln-net.dll reports it)");
    const KilnOwner net = owner("service:kiln-net.dll");
    CHECK(rep(net, "net.steam_messages", P, KILN_CAP_REASON_SESSION, "waits for Steam") == KILN_OK &&
              is("net.steam_messages", P, KILN_CAP_REASON_SESSION) && get("net.steam_messages").source == "service:kiln-net.dll",
          "steam messages: kiln-net.dll may report it pending");
    CHECK(rep(net, "net.steam_messages", A, KILN_CAP_REASON_NONE, "resolved") == KILN_OK && is("net.steam_messages", A, 0) &&
              (get("net.steam_messages").flags & KILN_CAP_FLAG_SESSION),
          "steam messages: then available, a session row");
    revoke(net);
    caps::service_dll("kiln-net.dll", "skipped", "kiln_plugin_main returned 3 (unavailable)");
    const Got missing = get("net.steam_messages");
    CHECK(missing.state == U && missing.reason == KILN_CAP_REASON_SERVICE_MISSING &&
              missing.text.rfind("kiln.net did not start: kiln-net.dll skipped", 0) == 0 && missing.source == "core",
          "steam messages: kiln-net.dll did not start: service-missing (%s)", missing.text.c_str());
    caps::service_dll("kiln-items.dll", "failed", "LoadLibrary failed (126)");
    CHECK(get("net.steam_messages").text == missing.text, "steam messages: another DLL's failure leaves it alone");
}

void json_file() {
    using nlohmann::json;
    reset();
    caps::core_rows(false, false, "the game image cannot be parsed");
    const KilnOwner o = owner("host");
    rep(o, "items.moves", P, KILN_CAP_REASON_SESSION, "no world is loaded yet");
    rep(o, "z.future", U, 14, "bad \xFF byte");
    rep(o, "z.unread", U, KILN_CAP_REASON_NOT_APPLICABLE, "no reader of movement.slide.lateralAcceleration on this build");
    rep(o, "z.reserved", U, KILN_CAP_REASON_RESERVED, "this version of Kiln does not build it");
    rep(o, "z.conflict", U, KILN_CAP_REASON_CONFLICT, "symbol items/Find: changed by find.dll [greeneye/find/find.dll]");
    rep(o, "a.ok", A, 0, "v3");
    json doc = json::parse(caps::render(kMustEnd));
    bool top = doc["format"] == 1 && doc["kiln"].is_string() && doc["pid"] == 4242 && doc["written"].is_string() &&
               doc["side"] == "server" && doc["exe"]["sha256"].is_string() && doc["exe"]["verified"] == false &&
               doc["hooks"] == false && doc["safeIdle"] == "the game image cannot be parsed" &&
               doc["generation"] == T->generation() && doc["capabilities"].is_array();
    CHECK(top, "json: the schema's top-level fields, safe idle with its sentence");
    bool rows = doc["capabilities"].size() == T->count();
    std::string last;
    for (const auto& r : doc["capabilities"]) {
        rows = rows && r["name"].is_string() && r["state"].is_string() && r["reason"].is_string() &&
               r["reasonText"].is_string() && r["source"].is_string() && r["name"].get<std::string>() > last;
        rows = rows && (!r.contains("session") || r["session"] == true);
        last = r["name"].get<std::string>();
    }
    CHECK(rows, "json: every row has name, state, reason, reasonText and source, sorted by name");
    auto row = [&](const std::string& n) {
        for (const auto& r : doc["capabilities"])
            if (r["name"] == n) return r;
        return json();
    };
    CHECK(row("items.moves")["state"] == "pending" && row("items.moves")["reason"] == "session" &&
              row("items.moves")["session"] == true && row("a.ok")["state"] == "available" &&
              row("a.ok")["reason"] == "none" && !row("a.ok").contains("session") &&
              row("kiln.caps")["source"] == "core",
          "json: state and reason names, session only on session rows");
    CHECK(row("z.future")["reason"] == "other-14" && row("z.future")["state"] == "unavailable" &&
              row("z.future")["reasonText"].get<std::string>().find("bad ") == 0,
          "json: a code with no name is other-<n>; a bad UTF-8 byte does not stop the file");
    // kiln#265: another module's change to code a capability needs, as the launcher's Conflicts page reads it
    CHECK(row("z.conflict")["reason"] == "conflict" && row("z.conflict")["state"] == "unavailable" &&
              row("z.conflict")["reasonText"] == "symbol items/Find: changed by find.dll [greeneye/find/find.dll]" &&
              KILN_CAP_REASON_CONFLICT == 11 && KILN_CAP_REASON_UNKNOWN == 10,
          "json: reason 11 is conflict, appended after unknown (10, never stored), with its text as reported");
    CHECK(get("z.conflict").reason == KILN_CAP_REASON_CONFLICT && get("z.conflict").state == U &&
              rep(o, "z.conflict2", U, KILN_CAP_REASON_UNKNOWN, "x") == KILN_ERR_INVALID_ARGUMENT,
          "caps: a conflict row is stored with its reason; unknown (10) is still refused");
    // 0.2.0-dev.33.3 J1: a field the game provably never reads on this build, appended after conflict (11)
    CHECK(row("z.unread")["reason"] == "not-applicable" && row("z.unread")["state"] == "unavailable" &&
              row("z.unread")["reasonText"] == "no reader of movement.slide.lateralAcceleration on this build" &&
              KILN_CAP_REASON_NOT_APPLICABLE == 12 && KILN_CAP_REASON_CONFLICT == 11,
          "json: reason 12 is not-applicable, appended after conflict, with its text as reported");
    CHECK(get("z.unread").reason == KILN_CAP_REASON_NOT_APPLICABLE && get("z.unread").state == U &&
              rep(o, "z.unread2", A, KILN_CAP_REASON_NOT_APPLICABLE, "x") == KILN_ERR_INVALID_ARGUMENT &&
              rep(o, "z.unread2", KILN_CAP_PENDING, KILN_CAP_REASON_NOT_APPLICABLE, "x") == KILN_ERR_INVALID_ARGUMENT &&
              get("z.unread2").rc == KILN_ERR_NOT_FOUND,
          "caps: a not-applicable row can only be stored unavailable");
    // 0.2.0-dev.33.22: a feature this version of Kiln does not build, appended after not-applicable (12)
    CHECK(row("z.reserved")["reason"] == "reserved" && row("z.reserved")["state"] == "unavailable" &&
              row("z.reserved")["reasonText"] == "this version of Kiln does not build it" &&
              KILN_CAP_REASON_RESERVED == 13 && KILN_CAP_REASON_NOT_APPLICABLE == 12,
          "json: reason 13 is reserved, appended after not-applicable, with its text as reported");
    CHECK(get("z.reserved").reason == KILN_CAP_REASON_RESERVED && get("z.reserved").state == U &&
              rep(o, "z.reserved2", A, KILN_CAP_REASON_RESERVED, "x") == KILN_ERR_INVALID_ARGUMENT &&
              rep(o, "z.reserved2", KILN_CAP_PENDING, KILN_CAP_REASON_RESERVED, "x") == KILN_ERR_INVALID_ARGUMENT &&
              get("z.reserved2").rc == KILN_ERR_NOT_FOUND && kiln_caps_held(T, ks("z.reserved")) == 0,
          "caps: a reserved row can only be stored unavailable, and it is no gate hold");
    // Since 0.2.0-dev.32.17: the boot the report belongs to, as boot.json says it. boot.cpp names it before anything is
    // written; without it (a host test, an older core) the fields are left out, never empty.
    CHECK(!doc.contains("bootId") && !doc.contains("bootStarted"), "json: no boot named, no bootId or bootStarted");
    caps::set_boot("0123456789abcdef0123456789abcdef", "2026-11-11T22:39:58.250Z");
    doc = json::parse(caps::render(kMustEnd));
    CHECK(doc["bootId"] == "0123456789abcdef0123456789abcdef" && doc["bootStarted"] == "2026-11-11T22:39:58.250Z" &&
              doc["written"] == "2026-11-11T22:40:00Z" && doc["pid"] == 4242 && doc["capabilities"].is_array(),
          "json: bootId and bootStarted are boot.json's, beside the other fields");
    caps::set_boot("", "2026-11-11T22:39:58.250Z");
    doc = json::parse(caps::render(kMustEnd));
    CHECK(!doc.contains("bootId") && doc["bootStarted"] == "2026-11-11T22:39:58.250Z",
          "json: failed entropy omits bootId, but retains boot.json's millisecond start");
    caps::set_boot("", "");
    caps::core_rows(true, true, "");
    doc = json::parse(caps::render(kMustEnd));
    CHECK(doc["hooks"] == true && doc["safeIdle"].is_null() && doc["exe"]["verified"] == true,
          "json: hooks on, safeIdle null");
}

// Since 0.2.0-dev.32.18: the file at a normal exit. api.cpp's unload_run calls exit_begins() before any on_unload
// handler; kiln-tools' handler then reports its rows off before it takes its hooks out (terrain_payment.cpp,
// presentation.cpp, terrain_carve.cpp). In 32.17 that teardown was the last thing written: a dedicated server's final
// capabilities.json listed build.paid_terrain and tools.material_lookup as symbol-missing ("hooks stopped") and
// build.filtered_terrain as policy, after all three had been available for the whole run. The file must keep the rows
// of the exit's start; the registry must go on showing the change.
void exit_keeps_rows() {
    using nlohmann::json;
    reset();
    const KilnOwner tools = owner("service:kiln-tools.dll"), child = owner("service:kiln-tools.dll child"),
                    plugin = owner("plugin:late.dll");
    const std::string paid = "tool pool item/rate shapes the game's paid and history-recorded material list";
    rep(tools, "build.paid_terrain", A, KILN_CAP_REASON_NONE, paid);
    rep(tools, "tools.material_lookup", A, KILN_CAP_REASON_NONE);
    rep(tools, "build.filtered_terrain", A, KILN_CAP_REASON_NONE);
    rep(tools, "tools.preview", U, KILN_CAP_REASON_WRONG_SIDE, "tool presentation is client-only");
    rep(child, "x.child", A, KILN_CAP_REASON_NONE, "goes with its owner");
    // a session row that went pending when the world stopped, seconds before the exit
    rep(tools, "tools.actions", P, KILN_CAP_REASON_SESSION, "no authoritative world session");
    const auto row = [](const json& doc, const std::string& name) {
        for (const auto& r : doc["capabilities"])
            if (r["name"] == name) return r;
        return json();
    };
    const json before = json::parse(caps::render(kMustEnd));
    caps::exit_begins();
    CHECK(json::parse(caps::render(kMustEnd))["capabilities"] == before["capabilities"],
          "exit: keeping the rows changes nothing in the file by itself");

    // the teardown of kiln-tools' on_unload, and a name first reported during the exit (added in either phase; what a
    // plugin's own on_unload reports for an existing row: exit_plugins_report)
    rep(tools, "build.paid_terrain", U, KILN_CAP_REASON_SYMBOL_MISSING, "terrain payment hooks stopped; paid tool actions refuse");
    rep(tools, "tools.material_lookup", U, KILN_CAP_REASON_SYMBOL_MISSING,
        "scoped terrain material lookup mapping is unavailable or its hook was refused");
    rep(tools, "build.filtered_terrain", U, KILN_CAP_REASON_POLICY, "terrain removal hooks are not installed");
    revoke(child);
    rep(plugin, "late.exit", A, KILN_CAP_REASON_NONE, "reported in on_unload");
    CHECK(is("build.paid_terrain", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
              is("tools.material_lookup", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
              is("build.filtered_terrain", U, KILN_CAP_REASON_POLICY) && get("x.child").rc == KILN_ERR_NOT_FOUND &&
              is("late.exit", A, KILN_CAP_REASON_NONE),
          "exit: the registry shows the teardown (a reader in the process sees what is true now)");

    const json doc = json::parse(caps::render(kMustEnd));
    json pt = row(doc, "build.paid_terrain"), ml = row(doc, "tools.material_lookup"),
         ft = row(doc, "build.filtered_terrain");  // not const: a missing row reads as null fields, a FAIL, not a throw
    CHECK(pt["state"] == "available" && pt["reason"] == "none" && pt["reasonText"] == paid &&
              pt["source"] == "service:kiln-tools.dll",
          "exit: build.paid_terrain keeps its running row in the file, not 'hooks stopped' (%s)", pt.dump().c_str());
    CHECK(ml["state"] == "available" && ml["reason"] == "none" && ft["state"] == "available" && ft["reason"] == "none",
          "exit: tools.material_lookup and build.filtered_terrain keep theirs (%s; %s)", ml.dump().c_str(),
          ft.dump().c_str());
    CHECK(row(doc, "tools.preview") == row(before, "tools.preview") && row(doc, "tools.actions") == row(before, "tools.actions") &&
              row(doc, "tools.actions")["state"] == "pending" && row(doc, "tools.actions")["session"] == true,
          "exit: rows that were off or pending before the exit are as they were");
    CHECK(!row(before, "x.child").is_null() && row(doc, "x.child") == row(before, "x.child"),
          "exit: a row whose owner went during the exit stays in the file");
    CHECK(row(doc, "late.exit")["state"] == "available" && row(doc, "late.exit")["source"] == "plugin:late.dll" &&
              row(doc, "late.exit")["reasonText"] == "reported in on_unload",
          "exit: a name first reported during the exit is added as reported");
    bool sorted = doc["capabilities"].size() == T->count() + 1;  // + x.child, gone from the registry
    std::string last;
    for (const auto& r : doc["capabilities"]) {
        sorted = sorted && r["name"].get<std::string>() > last;
        last = r["name"].get<std::string>();
    }
    CHECK(sorted && doc["generation"] == T->generation(),
          "exit: one row per name, sorted by name; the generation counts the teardown");

    // A handler that calls ExitProcess itself makes a second exit call: it must not take the teardown's rows.
    caps::exit_begins();
    rep(tools, "tools.material_lookup", U, KILN_CAP_REASON_FAULTED, "later");
    const json again = json::parse(caps::render(kMustEnd));
    CHECK(row(again, "build.paid_terrain")["state"] == "available" && row(again, "tools.material_lookup")["state"] == "available",
          "exit: a second call keeps the first call's rows");
    reset();
}

// Since 0.2.0-dev.32.18: what a plugin reports in its own on_unload reaches the file. api.cpp's unload_run calls
// exit_plugins_begin() after Kiln's own exit steps (its services' handlers, the task pool's park) and before the
// plugins' handlers. Kiln's teardown stays out of the file, also a core row derived from it later (tasks.pool after the
// park, refreshed at the plugin's report call); a plugin's own last word ("failed during unload") does not, since a
// plugin takes no hooks out at the exit (kiln_api.h, on_unload) and only it knows whether that is its final state.
void exit_plugins_report() {
    using nlohmann::json;
    reset();
    static std::atomic<int> pool{1};
    pool = 1;
    caps::core_rows(true, true, "");
    caps::tasks_pool_source(+[] { return pool.load(); });
    const KilnOwner tools = owner("service:kiln-tools.dll"), plugin = owner("plugin:saver.dll");
    rep(tools, "build.paid_terrain", A, KILN_CAP_REASON_NONE, "running");
    rep(plugin, "saver.final", A, KILN_CAP_REASON_NONE, "saves at exit");
    rep(plugin, "saver.worker", A, KILN_CAP_REASON_NONE, "worker running");
    const auto row = [](const json& doc, const std::string& name) {
        for (const auto& r : doc["capabilities"])
            if (r["name"] == name) return r;
        return json();
    };
    CHECK(is("tasks.pool", A, 0), "exit plugins: tasks.pool available while the game runs");
    caps::exit_begins();
    // Kiln's own exit steps: kiln-tools' teardown; the plugin's worker reports as kiln.tasks' cancel reaches it, before
    // the plugin's handler runs
    rep(tools, "build.paid_terrain", U, KILN_CAP_REASON_SYMBOL_MISSING, "terrain payment hooks stopped; paid tool actions refuse");
    rep(plugin, "saver.worker", U, KILN_CAP_REASON_POLICY, "worker cancelled");
    caps::exit_plugins_begin();
    pool = 0;  // the pool's state after the park; the core's row follows it at the next registry call (the report below)
    // the plugin's on_unload: its final save failed; and a name it first reports there
    CHECK(rep(plugin, "saver.final", U, KILN_CAP_REASON_FAULTED, "the final save failed during unload") == KILN_OK &&
              rep(plugin, "saver.exit", A, KILN_CAP_REASON_NONE, "unload ran") == KILN_OK,
          "exit plugins: the plugin's reports in its on_unload are taken");
    CHECK(is("tasks.pool", U, KILN_CAP_REASON_FAULTED) && is("build.paid_terrain", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
              is("saver.worker", U, KILN_CAP_REASON_POLICY) && is("saver.final", U, KILN_CAP_REASON_FAULTED),
          "exit plugins: the registry shows what is true now");
    const json doc = json::parse(caps::render(kMustEnd));
    json fin = row(doc, "saver.final"), ex = row(doc, "saver.exit");  // not const: a missing row reads as null fields
    CHECK(fin["state"] == "unavailable" && fin["reason"] == "faulted" &&
              fin["reasonText"] == "the final save failed during unload" && fin["source"] == "plugin:saver.dll" &&
              ex["state"] == "available",
          "exit plugins: a plugin's report in its on_unload is written as reported, also for a row that was there (%s)",
          fin.dump().c_str());
    json pt = row(doc, "build.paid_terrain"), tp = row(doc, "tasks.pool"), wk = row(doc, "saver.worker");
    CHECK(pt["state"] == "available" && pt["reasonText"] == "running" && tp["state"] == "available" &&
              wk["state"] == "available" && wk["reasonText"] == "worker running",
          "exit plugins: what changed during Kiln's own steps stays as the exit found it, also a core row refreshed "
          "later (%s; %s; %s)",
          pt.dump().c_str(), tp.dump().c_str(), wk.dump().c_str());
    caps::tasks_pool_source(nullptr);
    reset();
}

// Polls until done() holds, at most kMustEnd.
template <class F>
bool poll_until(F done) {
    const auto give_up = std::chrono::steady_clock::now() + kMustEnd;
    while (!done()) {
        if (std::chrono::steady_clock::now() > give_up) return false;
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    return true;
}
bool wait_writes(size_t n) {
    return poll_until([n] { return writes() >= n; });
}
// The writer thread looked at the time set last (see fake_clock) and is done deciding: the test then takes g_wmutex,
// under which the writer measures its gap and takes a write, so the writer is either waiting out its gap or has taken
// a write (g_in_flight). True for the first: a must-not-write check that follows proves the writer saw the change and
// the time, and chose to wait. Called while something is dirty: a writer found clean has written it (false at once).
bool writer_waits() {
    bool seen = false, idle = false;
    poll_until([&] {
        {
            std::lock_guard l(t_clock_mutex);
            seen = t_seen_epoch == t_clock_epoch;
        }
        std::lock_guard l(caps::g_wmutex);
        idle = !caps::g_in_flight;
        return seen || (idle && !caps::g_dirty);
    });
    return seen && idle;
}
// Nothing dirty and no write in flight: the writer thread takes no write until the next change marks the file dirty.
// Polls, since a write that just reached the stub has not ended yet.
bool writer_clean() {
    return poll_until([] {
        std::lock_guard l(caps::g_wmutex);
        return !caps::g_dirty && !caps::g_in_flight;
    });
}

void writer() {
    reset();
    caps::g_clock = &fake_clock;
    set_clock(10000);
    const auto dir = std::filesystem::path("state-dir");
    t_paths.state = dir;
    const KilnOwner o = owner("host");
    rep(o, "w.zero", A, 0);
    CHECK(writes() == 0 && caps::flush(), "writer: nothing is written before boot completes");
    caps::boot_complete();
    CHECK(writes() == 1 && t_last_file == dir / "capabilities.json" && last_write().find("w.zero") != std::string::npos,
          "writer: boot_complete writes at once, to <state>/capabilities.json");
    rep(o, "w.one", A, 0);
    set_clock(10999);
    CHECK(writer_waits() && writes() == 1, "writer: a change within the second waits (the writer saw it at 10999)");
    set_clock(11000);
    CHECK(wait_writes(2) && writes() == 2 && last_write().find("w.one") != std::string::npos,
          "writer: written once the second is over");
    for (int i = 0; i < 20; ++i) {
        rep(o, "w.many", U, KILN_CAP_REASON_POLICY, "step " + std::to_string(i));
        set_clock(11000 + i * 40);
    }
    CHECK(writer_waits() && writes() == 2, "writer: twenty changes in the next second, no write yet");
    set_clock(12000);
    CHECK(wait_writes(3), "writer: then one write");
    CHECK(writer_clean() && writes() == 3 && last_write().find("step 19") != std::string::npos,
          "writer: one write with the last state, and nothing left dirty");
    set_clock(50000);
    CHECK(writer_clean() && writes() == 3 && caps::flush() && writes() == 3,
          "writer: nothing dirty, nothing written (thread or flush)");
    rep(o, "w.last", A, 0);
    CHECK(caps::flush() && writes() == 4 && last_write().find("w.last") != std::string::npos,
          "writer: flush writes what is dirty at once, inside the second");
    set_clock(60000);
    CHECK(writer_clean() && writes() == 4, "writer: after flush the thread has nothing left to write");
}

size_t attempts() {
    std::lock_guard l(t_mutex);
    return t_attempts.size();
}
bool wait_attempts(size_t n) {
    return poll_until([n] { return attempts() >= n; });
}
size_t infos_with(const char* what) {
    std::lock_guard l(t_mutex);
    return std::count_if(t_infos.begin(), t_infos.end(), [&](const std::string& s) { return s.find(what) != std::string::npos; });
}
void fail_next(int n) {
    std::lock_guard l(t_mutex);
    t_fail_next = n;
}
void block(bool on) {
    {
        std::lock_guard l(t_mutex);
        t_block = on;
    }
    t_write_cv.notify_all();
}
bool wait_in_write() {
    std::unique_lock l(t_mutex);
    return t_write_cv.wait_for(l, kMustEnd, [] { return t_in_write; });
}
bool in_write() {
    std::lock_guard l(t_mutex);
    return t_in_write;
}

// A write that fails (the stub's t_fail_next, as Wine's replacing rename while a reader holds the file) is tried again
// after the gap, without another change; flush() keeps the dirt of a failed write and waits for a write in flight.
// Runs after writer(): the writer thread is up, the last write was at fake 50000.
void writer_retry() {
    const KilnOwner o = owner("host");
    const size_t a0 = attempts(), w0 = writes();
    set_clock(70000);
    fail_next(2);
    rep(o, "r.one", A, 0);
    CHECK(wait_attempts(a0 + 1) && writes() == w0, "retry: the writer's write fails");
    set_clock(70999);
    CHECK(writer_waits() && attempts() == a0 + 1, "retry: no second try within the second (no busy loop)");
    set_clock(71000);
    CHECK(wait_attempts(a0 + 2) && writes() == w0, "retry: tried again once the second is over, with no new change; fails again");
    set_clock(71999);
    CHECK(writer_waits() && attempts() == a0 + 2, "retry: still at most one try a second across failures");
    set_clock(72000);
    CHECK(wait_writes(w0 + 1) && attempts() == a0 + 3 && last_write().find("r.one") != std::string::npos,
          "retry: the third try writes, and the file holds the change");
    set_clock(90000);
    CHECK(writer_clean() && attempts() == a0 + 3 && writes() == w0 + 1, "retry: then parked, nothing dirty");
    CHECK(infos_with("cannot write") == 1 && infos_with("written again") == 1,
          "retry: one line for the failures, one when writing works again");

    // flush: a failed one keeps the dirt, the next one writes
    const size_t w1 = writes();
    fail_next(1);
    {
        std::lock_guard l(caps::g_wmutex);
        caps::g_last_write = 90000;  // as if written just now: the writer thread waits out its gap, flush ignores it
    }
    rep(o, "r.two", A, 0);
    const bool first = caps::flush();
    CHECK(!first && writes() == w1, "flush: a failed write answers false");
    const bool second = caps::flush();
    CHECK(second && writes() == w1 + 1 && last_write().find("r.two") != std::string::npos,
          "flush: the dirt of the failed write stayed, so the next flush writes it");

    // flush during the writer's write in flight. The stub holds that write for as long as the test says, so flush's own
    // bound (1 s) runs out with the write still in flight: flush answers false and writes nothing (it never claims a
    // file it has not seen written). Then the write ends, and flush answers true with no second write.
    const size_t w2 = writes();
    rep(o, "r.three", A, 0);
    block(true);
    set_clock(91000);  // past flush's last try (90000): the writer takes the write and stays inside it
    const bool entered = wait_in_write();
    auto f0 = std::chrono::steady_clock::now();
    const bool held = caps::flush();
    const auto waited = std::chrono::steady_clock::now() - f0;
    const bool still = in_write() && writes() == w2;
    block(false);
    // flush took its whole bound before it answered: it waited for the write in flight (a flush that gave up at once
    // would answer false too). A lower bound, so a loaded machine cannot fail it.
    CHECK(entered && !held && still && waited >= std::chrono::milliseconds(1000),
          "flush: a write in flight past flush's bound: flush waits its 1 s for it, answers false and writes nothing "
          "(%lld ms)",
          static_cast<long long>(std::chrono::duration_cast<std::chrono::milliseconds>(waited).count()));
    CHECK(wait_writes(w2 + 1) && writer_clean() && caps::flush() && writes() == w2 + 1 &&
              last_write().find("r.three") != std::string::npos,
          "flush: once the write in flight is in the file, flush answers true (one write)");

    // the write in flight fails: its dirt comes back, the writer waits out its gap (the fake clock stays), and flush
    // writes itself
    const size_t w3 = writes(), a3 = attempts();
    rep(o, "r.four", A, 0);
    fail_next(1);
    block(true);
    set_clock(92000);
    const bool entered2 = wait_in_write();
    f0 = std::chrono::steady_clock::now();
    const bool held2 = caps::flush();
    const auto waited2 = std::chrono::steady_clock::now() - f0;
    block(false);
    const bool failed = wait_attempts(a3 + 1) && poll_until([] {
        std::lock_guard l(caps::g_wmutex);
        return caps::g_dirty && !caps::g_in_flight;
    });
    const bool result = caps::flush();
    CHECK(entered2 && !held2 && waited2 >= std::chrono::milliseconds(1000) && failed && result && writes() == w3 + 1 &&
              attempts() == a3 + 2 && last_write().find("r.four") != std::string::npos,
          "flush: waits its 1 s for a write in flight; when that write fails, flush does it again and answers true");
}

// The exit through the file itself (exit_keeps_rows has the rules): the exit path's last write (flush, as api.cpp's
// unload_flush calls it after the handlers) after kiln-tools' teardown. Runs after writer_retry(): the writer thread
// is up and, on the fake clock that no longer moves, waits out its gap, so the write here is flush's (a write of the
// thread would hold the same text).
void exit_keeps_file() {
    using nlohmann::json;
    const KilnOwner tools = owner("service:kiln-tools.dll");
    rep(tools, "build.paid_terrain", A, KILN_CAP_REASON_NONE, "running");
    CHECK(caps::flush() && last_write().find("\"running\"") != std::string::npos, "exit file: the running row is in the file");
    caps::exit_begins();
    const size_t w0 = writes();
    rep(tools, "build.paid_terrain", U, KILN_CAP_REASON_SYMBOL_MISSING, "terrain payment hooks stopped; paid tool actions refuse");
    const bool flushed = caps::flush();
    const json doc = json::parse(last_write());  // a local: C++20 does not keep a range-for's inner temporaries
    json found;
    for (const auto& r : doc["capabilities"])
        if (r["name"] == "build.paid_terrain") found = r;
    CHECK(flushed && writes() == w0 + 1 && found["state"] == "available" && found["reasonText"] == "running" &&
              is("build.paid_terrain", U, KILN_CAP_REASON_SYMBOL_MISSING),
          "exit file: written after the teardown, capabilities.json still says available (%s)", found.dump().c_str());
    reset();  // the next tests' rows are not kept
}

// No registry entry point after the fault: a subscriber (the managed snapshot's source), the stored rows and the
// file must follow on their own, even though no later tick or capability query runs.
void idle_tick_fault(const std::filesystem::path& dir) {
    Loaded image;
    sigdb::init_code();  // a second test image in this process; code()'s once_flag has already run
    reset();
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    t_tick = t_lifecycle = true;
    caps::core_rows(true, true, "");
    CHECK(is("tick", A, 0) && is("tick.wait_jobs", A, 0) && is("world.lifecycle", A, 0),
          "idle fault: all watched rows start available (%s; %s; %s)", get("tick").text.c_str(),
          get("tick.wait_jobs").text.c_str(), get("world.lifecycle").text.c_str());
    set_clock(100000);
    caps::boot_complete();
    Seen seen;
    KilnHandle h = 0;
    T->subscribe(owner("host"), &record_change, &seen, &h);
    // The writer parks with a clean file: woken once, it read the tick hook's state (refresh_tick, the top of its round)
    // and, with nothing dirty, has nothing to do but wait. Moving this fake clock does not wake it after the fault.
    {
        std::lock_guard c(t_clock_mutex);
        ++t_tick_epoch;
    }
    caps::g_wcv.notify_all();  // one more round now rather than at its next second
    const bool parked = poll_until([] {
        {
            std::lock_guard l(t_clock_mutex);
            if (t_tick_seen != t_tick_epoch) return false;
        }
        std::lock_guard l(caps::g_wmutex);
        if (!caps::g_dirty && !caps::g_in_flight) return true;
        std::lock_guard c(t_clock_mutex);  // not clean yet: one more round
        ++t_tick_epoch;
        return false;
    });
    CHECK(parked, "idle fault: the writer read the tick hook's state and parked with nothing dirty");
    const size_t before = writes();
    const auto start = std::chrono::steady_clock::now();
    {
        std::lock_guard l(t_clock_mutex);
        t_now = 101000;
    }
    t_tick = t_lifecycle = false;
    // the three tick rows and, derived from the same hooks, the server world's stop_drain row (dev.29). The writer
    // looks each second; how long it took is shown, not checked (a loaded machine stretches it).
    poll_until([&] { return seen.size() >= 4 && writes() > before; });
    const auto took = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - start);
    bool rows = true;
    {
        std::lock_guard l(caps::g_mutex);
        for (const char* name : {"tick", "tick.wait_jobs", "world.lifecycle", "world.stop_drain.server"}) {
            const auto& row = caps::g_names.at(name).last;
            rows = rows && row.state == U && row.reason == KILN_CAP_REASON_FAULTED;
        }
    }
    CHECK(rows && seen.size() == 4 && writes() > before,
          "idle fault: rows, subscriber snapshot and file follow without a registry call (rows %d, events %zu, writes %zu -> %zu, after %lld ms)",
          rows, seen.size(), before, writes(), static_cast<long long>(took.count()));
    const auto doc = nlohmann::json::parse(last_write());
    unsigned faulted = 0;
    for (const auto& row : doc["capabilities"])
        if ((row["name"] == "tick" || row["name"] == "tick.wait_jobs" || row["name"] == "world.lifecycle" ||
             row["name"] == "world.stop_drain.server") &&
            row["state"] == "unavailable" && row["reason"] == "faulted") ++faulted;
    CHECK(faulted == 4, "idle fault: capabilities.json holds all four faulted rows");
    T->unsubscribe(h);
    reset();
    sigdb::g_core = sigdb::Resolver();
}

}  // namespace

// The client gate (gates.h): held names read unavailable/policy with the check ids, whatever else reports them;
// kiln.json's "preview" lifts them; a held name may be reported pending.
void client_gate(const std::filesystem::path& dir) {
    namespace gates = kiln::gates;
    Loaded x;
    sigdb::init_code();  // a second test image in this process; code()'s once_flag has already run
    t_tick = t_lifecycle = true;
    static const gates::Gate list[] = {
        {"items.fuel", "99-fuel-a, 99-fuel-b", gates::kBoth},        // a sigdb feature whose symbols resolve
        {"camera.fov", "03-c11", gates::kBoth},                      // a service's own row
        {"markers.compass", "04-m03", gates::kClient},               // held on the client only
        {"queries.server_only", "01-q1", gates::kServer},
        {nullptr, nullptr, 0},
    };
    const auto boot = [&](uint32_t side, bool all, std::vector<std::string> names) {
        reset();
        resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
        gates::use_list_for_tests(list);
        gates::configure(side, all, names);
        caps::core_rows(true, true, "");
    };
    const auto warned = [](const std::string& part) {
        std::lock_guard l(t_mutex);
        for (const std::string& i : t_infos)
            if (i.find(part) != std::string::npos) return true;
        return false;
    };

    // Early plugins and in-core init callbacks can query the table before core_rows has run.
    reset();
    gates::use_list_for_tests(list);
    gates::configure(KILN_SIDE_SERVER, false, {});
    CHECK(kiln_caps_held(T, ks("camera.fov")) == 1,
          "gate: an init callback sees the hold before core_rows and leaves its hook off");
    const KilnOwner early = owner("plugin:early");
    rep(early, "camera.fov", A, KILN_CAP_REASON_NONE);
    CHECK(is("camera.fov", U, KILN_CAP_REASON_POLICY),
          "gate: a service reporting before core_rows cannot expose a held row as available");
    revoke(early);
    reset();
    gates::use_list_for_tests(list);  // init_image failed: configure is never called
    CHECK(kiln_caps_held(T, ks("markers.compass")) == 1 && kiln_caps_held(T, ks("queries.server_only")) == 1,
          "gate: early safe-idle readers see holds from both sides before core_rows");

    boot(KILN_SIDE_SERVER, false, {});
    const Got fuel = get("items.fuel");
    CHECK(fuel.rc == KILN_OK && fuel.state == U && fuel.reason == KILN_CAP_REASON_POLICY &&
              fuel.text == "game test pending: 99-fuel-a, 99-fuel-b" && fuel.source == "core" && sigdb::feature("items.fuel"),
          "gate: a held sigdb feature whose symbols resolved reads unavailable, policy, with its check ids (%s)",
          fuel.text.c_str());
    CHECK(gates::is_held("items.fuel") && gates::is_held("camera.fov") && !gates::is_held("net.kick") &&
              !gates::is_held("items.fue") && !gates::is_held(""),
          "gate: is_held answers for exactly the held names (KilnApi.feature() asks it)");
    CHECK(is("net.kick", A, 0) && is("tick", A, 0), "gate: names that are not held are untouched");
    CHECK(is("camera.fov", U, KILN_CAP_REASON_POLICY) && get("camera.fov").text == "game test pending: 03-c11",
          "gate: a held name nobody else reports has its row already, before any service loads");
    CHECK(is("queries.server_only", U, KILN_CAP_REASON_POLICY) && get("markers.compass").rc == KILN_ERR_NOT_FOUND &&
              !gates::is_held("markers.compass"),
          "gate: on a server, a client-only gate holds nothing and a server-only one holds");

    // whatever a service reports, the held row is what a reader sees; the helper of kiln_caps.h says so
    const KilnOwner svc = owner("service:kiln-camera.dll");
    CHECK(rep(svc, "camera.fov", A, KILN_CAP_REASON_NONE, "v1") == KILN_OK && is("camera.fov", U, KILN_CAP_REASON_POLICY) &&
              get("camera.fov").text == "game test pending: 03-c11",
          "gate: a service's 'available' does not show while the name is held");
    CHECK(rep(svc, "camera.fov", U, KILN_CAP_REASON_RESERVED, "not in this version") == KILN_OK &&
              is("camera.fov", U, KILN_CAP_REASON_POLICY) && get("camera.fov").text == "game test pending: 03-c11" &&
              get("camera.fov").source == "core" && kiln_caps_held(T, ks("camera.fov")) == 1,
          "gate: a service's 'reserved' cannot replace the hold a reader sees (the core's gate report wins)");
    CHECK(kiln_caps_held(T, ks("camera.fov")) == 1 && kiln_caps_held(T, ks("items.fuel")) == 1 &&
              kiln_caps_held(T, ks("net.kick")) == 0 && kiln_caps_held(T, ks("no.such.row")) == 0 &&
              kiln_caps_held(nullptr, ks("camera.fov")) == 0,
          "gate: kiln_caps_held is true for held rows only");
    CHECK(rep(svc, "queries.server_only", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "no world yet") == KILN_OK &&
              is("queries.server_only", U, KILN_CAP_REASON_POLICY) && (get("queries.server_only").flags & KILN_CAP_FLAG_SESSION),
          "gate: a held name may be reported pending (the gate's report does not make it a static core row)");
    CHECK(rep(svc, "items.fuel", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION) == KILN_OK,
          "gate: also when the held name is a sigdb feature");
    const KilnOwner other = owner("mod:policy");
    rep(other, "net.kick", U, KILN_CAP_REASON_POLICY, "switched off by the server's rules");
    CHECK(kiln_caps_held(T, ks("net.kick")) == 0, "gate: a row that is off for another policy reason is not 'held'");
    revoke(svc);
    revoke(other);
    CHECK(is("camera.fov", U, KILN_CAP_REASON_POLICY), "gate: the held row stays when the reporting service goes");

    // a tick refresh rebuilds feature rows: a held tick-family feature must stay held
    static const gates::Gate tick_list[] = {{"tick.wait_jobs", "99-t1", gates::kBoth}, {nullptr, nullptr, 0}};
    reset();
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    gates::use_list_for_tests(tick_list);
    gates::configure(KILN_SIDE_SERVER, false, {});
    caps::core_rows(true, true, "");
    t_tick = false;
    CHECK(is("tick", U, KILN_CAP_REASON_FAULTED) && is("tick.wait_jobs", U, KILN_CAP_REASON_POLICY), 
          "gate: a refresh of the tick rows does not replace a held one");
    t_tick = true;
    CHECK(is("tick", A, 0) && is("tick.wait_jobs", U, KILN_CAP_REASON_POLICY) &&
              get("tick.wait_jobs").text == "game test pending: 99-t1",
          "gate: and when the hook is back the held row still says the game test is pending");

    // the client side
    boot(KILN_SIDE_CLIENT, false, {});
    CHECK(is("markers.compass", U, KILN_CAP_REASON_POLICY) && get("queries.server_only").rc == KILN_ERR_NOT_FOUND &&
              is("items.fuel", U, KILN_CAP_REASON_POLICY),
          "gate: on a client, the client-only gate holds and the server-only one does not");

    // kiln.json "preview": names
    {
        std::lock_guard l(t_mutex);
        t_infos.clear();
    }
    boot(KILN_SIDE_SERVER, false, {"items.fuel", "markers.compass", "no.such.gate"});
    CHECK(is("items.fuel", A, 0) && get("items.fuel").source == "sigdb" && !gates::is_held("items.fuel") &&
              is("camera.fov", U, KILN_CAP_REASON_POLICY),
          "preview: a named gate is lifted (the feature's own row shows), the others hold");
    CHECK(warned("'no.such.gate'") && !warned("'markers.compass'") && !warned("'items.fuel'"),
          "preview: a name the list does not hold is a warning; a gate of the other side is not");
    // kiln.json "preview": true
    boot(KILN_SIDE_SERVER, true, {});
    CHECK(is("items.fuel", A, 0) && get("camera.fov").rc == KILN_ERR_NOT_FOUND && gates::held().empty() &&
              !gates::is_held("camera.fov"),
          "preview: true lifts every gate (a name nobody reports has no row)");

    // safe idle: held rows keep the gate's text; everything else says why hooks are off
    reset();
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    gates::use_list_for_tests(list);
    gates::configure(KILN_SIDE_SERVER, false, {});
    caps::core_rows(false, false, "the build is not verified");
    t_tick = false;
    CHECK(is("items.fuel", U, KILN_CAP_REASON_POLICY) && get("items.fuel").text == "game test pending: 99-fuel-a, 99-fuel-b" &&
              get("net.kick").text == "the build is not verified",
          "gate: in safe idle a held row still names its checks");
    t_tick = true;

    // the compiled list (native/core/gates/*.json): every name is a capability name, sorted, with checks
    gates::use_list_for_tests(nullptr);
    bool good = true;
    std::string prev;
    for (const gates::Held& h : gates::held()) {
        good = good && caps::name_ok(h.name) && h.text.size() > std::strlen(KILN_CAP_GATE_TEXT) && prev < h.name;
        prev = h.name;
    }
    CHECK(good, "gate: the compiled list holds %zu well-formed, distinct names", gates::held().size());
    gates::configure(KILN_SIDE_SERVER, false, {});
    reset();

    // the release hold of Kiln's interpreter for ShroudForge mods (sfi_release_policy.h) as kiln.caps shows it
    {
        namespace sfi = kiln::sfi_release_policy;
        const auto sfi_boot = [&](bool all, std::vector<std::string> names) {
            reset();
            resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
            gates::use_list_for_tests(nullptr);  // the compiled list: native/core/gates/sfi.json and the policy
            gates::configure(KILN_SIDE_CLIENT, all, names);
            caps::core_rows(true, true, "");
        };
        // the compiled list holds kiln-sfi.interpreter while it is a preview; without that row it is a normal choice
        bool listed = false;
        for (const gates::Gate* g = gates::kBuiltIn; g->name; ++g)
            listed = listed || (std::string_view(g->name) == sfi::kInterpreter && g->side == gates::kBoth);
        sfi_boot(false, {});
        if (listed)
            CHECK(is("kiln-sfi.interpreter", U, KILN_CAP_REASON_POLICY) && kiln_caps_held(T, ks("kiln-sfi.interpreter")) == 1 &&
                      get("kiln-sfi.interpreter").text.find("sfi-ui-page") != std::string::npos,
                  "sfi: kiln-sfi.interpreter reads held, with its guided checks, and kiln_caps_held is true");
        else
            CHECK(get("kiln-sfi.interpreter").rc == KILN_ERR_NOT_FOUND && kiln_caps_held(T, ks("kiln-sfi.interpreter")) == 0 &&
                      !gates::is_held("kiln-sfi.interpreter"),
                  "sfi: without its row kiln-sfi.interpreter is not held, with no preview (a name nobody reports has no row)");
        CHECK(is("kiln-sfi.sf18", U, KILN_CAP_REASON_POLICY) && get("kiln-sfi.sf18").text == std::string(sfi::kVetoText),
              "sfi: kiln-sfi.sf18 reads held by the release policy's veto");
        const KilnOwner plugin = owner("plugin:kiln-sfi.dll");
        rep(plugin, "kiln-sfi.interpreter", A, KILN_CAP_REASON_NONE);
        rep(plugin, "kiln-sfi.sf18", A, KILN_CAP_REASON_NONE);
        if (listed)
            CHECK(is("kiln-sfi.interpreter", U, KILN_CAP_REASON_POLICY) && is("kiln-sfi.sf18", U, KILN_CAP_REASON_POLICY),
                  "sfi: a plugin's 'available' does not open either held row");
        else
            CHECK(is("kiln-sfi.interpreter", A, KILN_CAP_REASON_NONE) && is("kiln-sfi.sf18", U, KILN_CAP_REASON_POLICY),
                  "sfi: a plugin's 'available' reads as reported for the open interpreter, never for the sf18 veto");
        revoke(plugin);
        sfi_boot(true, {});
        CHECK(get("kiln-sfi.interpreter").rc == KILN_ERR_NOT_FOUND && !gates::is_held("kiln-sfi.interpreter"),
              "sfi: preview true lifts kiln-sfi.interpreter (a name nobody reports has no row)");
        CHECK(is("kiln-sfi.sf18", U, KILN_CAP_REASON_POLICY) && get("kiln-sfi.sf18").text == std::string(sfi::kVetoText) &&
                  kiln_caps_held(T, ks("kiln-sfi.sf18")) == 1 && gates::is_held("kiln-sfi.sf18"),
              "sfi: preview true does not lift kiln-sfi.sf18 (veto), and kiln_caps_held is true for it");
        sfi_boot(false, {"kiln-sfi.sf18", "kiln-sfi.interpreter"});
        CHECK(is("kiln-sfi.sf18", U, KILN_CAP_REASON_POLICY) && get("kiln-sfi.interpreter").rc == KILN_ERR_NOT_FOUND,
              "sfi: preview naming both rows lifts the interpreter only");
        gates::use_list_for_tests(nullptr);
        gates::configure(KILN_SIDE_SERVER, false, {});
        reset();
    }
}

// kiln.json "tasks": the four global knobs, their defaults, bounds, wrong types and side overrides (config.cpp).
void tasks_config(const std::filesystem::path& dir) {
    const auto old = t_paths.kiln;
    t_paths.kiln = dir / "tasks-config";
    std::filesystem::create_directories(t_paths.kiln);
    const auto read = [&](const char* text) {
        kiln::g_config = kiln::Config{};
        kiln::g_doc = nlohmann::json{};
        {
            std::lock_guard l(t_mutex);
            t_infos.clear();
        }
        write(t_paths.kiln / "kiln.json", text);
        kiln::load_config();
        kiln::apply_side(KILN_SIDE_SERVER);
        return kiln::config().tasks;
    };
    const auto warned = [&](const char* key, const char* bound) {
        std::lock_guard l(t_mutex);
        int n = 0;
        for (const auto& line : t_infos)
            n += line.find(std::string("tasks.") + key) != std::string::npos && line.find(bound) != std::string::npos;
        return n;
    };
    auto c = read(R"({})");
    CHECK(c.workers == 0 && c.long_running_global == 8 && c.watchdog_running_s == 30 && c.watchdog_queued_s == 30,
          "tasks config: absent: the defaults (workers 0 = clamp(cores/4, 1, 4), 8, 30 s, 30 s)");
    c = read(R"({"tasks":{"workers":3,"long_running_global":12,"watchdog_running_s":5,"watchdog_queued_s":600}})");
    CHECK(c.workers == 3 && c.long_running_global == 12 && c.watchdog_running_s == 5 && c.watchdog_queued_s == 600,
          "tasks config: values inside their bounds are taken (bounds inclusive)");
    c = read(R"({"tasks":{"workers":9,"long_running_global":0,"watchdog_running_s":4,"watchdog_queued_s":601}})");
    CHECK(c.workers == 0 && c.long_running_global == 8 && c.watchdog_running_s == 30 && c.watchdog_queued_s == 30 &&
              warned("workers", "1..8") == 1 && warned("long_running_global", "1..16") == 1 &&
              warned("watchdog_running_s", "5..600") == 1 && warned("watchdog_queued_s", "5..600") == 1,
          "tasks config: out of bounds: the default and one warning naming the key and its bound");
    c = read(R"({"tasks":{"workers":"4","long_running_global":2.5,"watchdog_running_s":true,"watchdog_queued_s":null}})");
    CHECK(c.workers == 0 && c.long_running_global == 8 && c.watchdog_running_s == 30 && c.watchdog_queued_s == 30 &&
              warned("workers", "1..8") == 1 && warned("long_running_global", "1..16") == 1 &&
              warned("watchdog_running_s", "5..600") == 1 && warned("watchdog_queued_s", "5..600") == 1,
          "tasks config: a wrong type: the default and one warning each");
    c = read(R"({"tasks":7})");
    {
        std::lock_guard l(t_mutex);
        int n = 0;
        for (const auto& line : t_infos) n += line.find("\"tasks\"") != std::string::npos;
        CHECK(c.workers == 0 && c.long_running_global == 8 && n == 1, "tasks config: \"tasks\" not an object: defaults, one warning");
    }
    c = read(R"({"tasks":{"workers":2,"watchdog_running_s":60},"server":{"tasks":{"workers":4}},"client":{"tasks":{"workers":1}}})");
    CHECK(c.workers == 4 && c.watchdog_running_s == 60, "tasks config: the side section overrides key by key; the rest stays");
    c = read(R"({"tasks":{"workers":2},"server":{"tasks":{"workers":99}}})");
    CHECK(c.workers == 0 && warned("workers", "1..8") == 1, "tasks config: an invalid side value gives the default, warned");
    t_paths.kiln = old;
}

void client_preview(const std::filesystem::path& dir) {
    const auto old = t_paths.kiln;
    t_paths.kiln = dir / "preview-config";
    std::filesystem::create_directories(t_paths.kiln);
    const auto read = [&](const char* text) {
        kiln::g_config = kiln::Config{};
        kiln::g_doc = nlohmann::json{};
        write(t_paths.kiln / "kiln.json", text);
        kiln::load_config();
        kiln::apply_side(KILN_SIDE_CLIENT);
        return kiln::config();
    };
    CHECK(read(R"({"preview":true})").preview_all && read(R"({"preview":"all"})").preview_all,
          "preview config: true and all lift every gate");
    CHECK(read(R"({"preview":["camera.fov",7,"items.fuel"]})").preview ==
              std::vector<std::string>({"camera.fov", "items.fuel"}),
          "preview config: a list keeps names and ignores non-strings");
    CHECK(!read(R"({"preview":true,"client":{"preview":["camera.fov"]}})").preview_all &&
              kiln::config().preview == std::vector<std::string>({"camera.fov"}) &&
              !read(R"({"preview":true,"client":{"preview":false}})").preview_all,
          "preview config: the side list or false replaces top-level true");
    for (const char* text : {R"({"preview":7})", R"({"preview":"true"})", R"({"preview":{}})",
                             R"({"preview":true,"client":{"preview":null}})"}) {
        const auto cfg = read(text);
        CHECK(!cfg.preview_all && cfg.preview.empty(), "preview config: a wrong type leaves all gates held (%s)", text);
    }
    const auto bad = read(R"({"preview":true,"client":{"clr":"bad","preview":false}})");
    CHECK(!bad.preview_all && bad.preview.empty(),
          "preview config: an unrelated malformed side key cannot discard preview false");
    std::filesystem::remove_all(t_paths.kiln);
    t_paths.kiln = old;
}

// The unconfigured path is also used after boot's early safe-idle exit. Its first callers may be worker threads.
void client_gate_threads() {
    namespace gates = kiln::gates;
    std::vector<std::string> names;
    for (int i = 0; i < 2048; ++i) names.push_back("gate." + std::to_string(i));
    std::vector<gates::Gate> list;
    for (const auto& name : names) list.push_back({name.c_str(), "99-thread", gates::kBoth});
    list.push_back({nullptr, nullptr, 0});
    gates::use_list_for_tests(list.data());
    std::barrier start(16);
    std::atomic<bool> good{true};
    std::vector<std::thread> readers;
    for (int i = 0; i < 16; ++i) readers.emplace_back([&] {
        start.arrive_and_wait();
        for (int n = 0; n < 20; ++n)
            if (!gates::is_held("gate.1024") || gates::held().size() != names.size()) good = false;
    });
    for (auto& reader : readers) reader.join();
    CHECK(good, "gate: concurrent first reads in safe idle keep every held name");
    std::atomic<bool> done{false};
    readers.clear();
    for (int i = 0; i < 8; ++i) readers.emplace_back([&] {
        while (!done)
            if (!gates::is_held("gate.1024") || gates::held().size() != names.size()) good = false;
    });
    for (int i = 0; i < 100; ++i) gates::configure(KILN_SIDE_CLIENT, false, {});
    done = true;
    for (auto& reader : readers) reader.join();
    CHECK(good, "gate: boot configuration can overlap readers without invalidating their lists");
    gates::use_list_for_tests(nullptr);
    gates::configure(KILN_SIDE_SERVER, false, {});
}

// A mod's own symbol fragment (kiln.hooks load_symbols: Symbols.LoadShipped) gives "sig/<modid>/<Name>" rows like Kiln's
// own described symbols, for as long as it is loaded (the owner's dev.30 client pass, ui-hooks.c8: the row of
// ClientHookSample's own descriptor was never registered, so the sample's Capabilities.Is check kept its hook off).
void fragment_rows(const std::filesystem::path& dir) {
    Loaded x;
    sigdb::init_code();  // a second test image in this process; code()'s once_flag has already run
    reset();
    t_tick = t_lifecycle = true;
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    caps::core_rows(true, true, "");
    const auto file = dir / "m-client.json";
    const char* const full = R"({"format":1,"side":"client","symbols":{
      "m/Tail":{"find":[{"pattern":"8B 81 ?? ?? ?? ?? C3"}],
                "sig":{"ret":"u32","args":[{"name":"self","type":"ptr"}],"abi":{"reads":["rcx"],"stack":[],"ret":"rax"}}},
      "m/Wrong":{"find":[{"pattern":"8B 81 ?? ?? ?? ?? C3"}],"sig":{"args":[{"name":"scale","type":"f32"}]}},
      "m/Gone":{"find":[{"pattern":"DE AD BE EF 01 02 03 04 05"}],"sig":{"args":[]}}
    }})";
    write(file, full);
    CHECK(get("sig/m/Tail").rc == KILN_ERR_NOT_FOUND, "fragment: no row before the fragment loads");
    sigdb::FragmentSummary fs;
    std::string err;
    CHECK(sigdb::load_fragment("m", file, {}, &fs, &err, 7), "fragment: loads (%s)", err.c_str());
    const uint64_t before = T->generation();
    caps::fragment_rows("m");
    CHECK(is("sig/m/Tail", A, KILN_CAP_REASON_NONE) && get("sig/m/Tail").source == "sigdb" && T->generation() > before,
          "fragment: a described symbol that resolved and fits is an available row, source sigdb (got %u %u '%s')",
          get("sig/m/Tail").state, get("sig/m/Tail").reason, get("sig/m/Tail").text.c_str());
    CHECK(is("sig/m/Wrong", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
              get("sig/m/Wrong").text == "symbol m/Wrong: descriptor arg 1 'scale' is xmm0, the function reads [rcx]",
          "fragment: a descriptor that does not fit the code is off with sigdb's reason (got '%s')", get("sig/m/Wrong").text.c_str());
    CHECK(is("sig/m/Gone", U, KILN_CAP_REASON_SYMBOL_MISSING) && get("sig/m/Gone").text.rfind("symbol m/Gone: ", 0) == 0,
          "fragment: a pattern that matches nowhere is off, naming the symbol (got '%s')", get("sig/m/Gone").text.c_str());
    CHECK(is("items.fuel", A, 0) && get("items.fuel").source == "sigdb", "fragment: Kiln's own feature rows stay");

    // a reload (hot reload, a new version of the mod) replaces the rows: a name it no longer has goes
    write(file, R"({"format":1,"symbols":{
      "m/Tail":{"find":[{"pattern":"8B 81 ?? ?? ?? ?? C3"}],
                "sig":{"ret":"u32","args":[{"name":"self","type":"ptr"}],"abi":{"reads":["rcx"],"stack":[],"ret":"rax"}}}
    }})");
    CHECK(sigdb::load_fragment("m", file, {}, &fs, &err, 7), "fragment: reloads");
    caps::fragment_rows("m");
    CHECK(is("sig/m/Tail", A, 0) && get("sig/m/Wrong").rc == KILN_ERR_NOT_FOUND && get("sig/m/Gone").rc == KILN_ERR_NOT_FOUND,
          "fragment: a reload keeps the rows it still has and drops the others");

    // the mod unloads: its rows go, Kiln's stay
    caps::fragment_gone("m");
    sigdb::unload_fragment("m");
    CHECK(get("sig/m/Tail").rc == KILN_ERR_NOT_FOUND && is("items.fuel", A, 0), "fragment: unloaded, its rows are gone");
    caps::fragment_gone("m");  // twice, or for a fragment never loaded: nothing
    caps::fragment_rows("nothing");
    CHECK(get("sig/nothing").rc == KILN_ERR_NOT_FOUND && is("items.fuel", A, 0), "fragment: an unknown id changes nothing");
    std::filesystem::remove(file);
}

// The build record's holds (docs/kiln/sigport.md "Holds"): a feature the running exe's record holds is off although its
// names resolved, under every policy; its row is unavailable for policy with the record's reason; kiln.log names each
// hold once; a name that is no feature is ignored with a warning; a hold never turns anything on; and the reader of
// "verified" (what an older core reads of a record) is not disturbed by the field.
bool logged(const std::string& part, size_t* count = nullptr) {
    std::lock_guard l(t_mutex);
    size_t n = 0;
    for (const std::string& i : t_infos)
        if (i.find(part) != std::string::npos) ++n;
    if (count) *count = n;
    return n != 0;
}
void clear_log() {
    std::lock_guard l(t_mutex);
    t_infos.clear();
    t_errors.clear();
}
// What boot.cpp's gate_holds does (boot.cpp has no host test; test-caps.sh checks its wiring).
void gate_holds(const std::vector<kiln::BuildHold>& holds, const std::vector<kiln::BuildHold>& features) {
    std::vector<kiln::gates::BuildHeld> rows;
    for (const auto& h : features) rows.push_back({h.name, h.reason, "feature"});
    for (const auto& h : holds)
        if (h.capability) rows.push_back({h.name, h.reason, "capability"});
    kiln::gates::set_build_holds(rows);
    caps::holds_changed();
}
std::string held_text(const std::string& reason) { return "game test pending: " + reason + " (held on this game build)"; }

void build_policy_config(const std::filesystem::path& dir) {
    const auto old = t_paths.kiln;
    t_paths.kiln = dir / "build-policy-config";
    std::filesystem::create_directories(t_paths.kiln);
    const auto file = t_paths.kiln / "kiln.json";
    const auto read = [&](const char* text, uint32_t side) {
        kiln::g_config = kiln::Config{};
        kiln::g_doc = nlohmann::json{};
        clear_log();
        if (text) write(file, text);
        else std::filesystem::remove(file);
        kiln::load_config();
        kiln::apply_side(side);
    };
    read(nullptr, KILN_SIDE_CLIENT);
    CHECK(logged("defaults (policy ask)"), "policy: missing config defaults to ask");
    read("{}", KILN_SIDE_SERVER);
    CHECK(logged("policy=ask"), "policy: an omitted setting defaults to ask on servers");
    const char* legacy = "{\n  \"policy\": \"verified-only\",\n  \"clr\": true,\n  \"plugins\": true,\n  \"log_level\": \"info\"\n}\n";
    read(legacy, KILN_SIDE_CLIENT);
    CHECK(logged("policy=ask"), "policy: the unchanged legacy client template is ask");
    read(legacy, KILN_SIDE_SERVER);
    CHECK(logged("policy=ask"), "policy: the unchanged legacy server template is ask");
    read(R"({"server":{"policy":"verified-only"}})", KILN_SIDE_SERVER);
    CHECK(logged("section: policy=verified-only"), "policy: preserve an explicit server override");
    read(R"({"policy":"verified-only","log_level":"debug"})", KILN_SIDE_CLIENT);
    CHECK(logged("policy=ask"), "policy: edits to other settings do not make the legacy default explicit");
    read("\xef\xbb\xbf{\r\n\"policy\":\"verified-only\",\r\n\"ui\":{\"language\":\"pl\"}\r\n}", KILN_SIDE_CLIENT);
    CHECK(logged("policy=ask"), "policy: top-level verified-only uses ask after a Windows rewrite with a BOM");
    read(R"({"policy":"any","client":{"policy":"verified-only"}})", KILN_SIDE_CLIENT);
    CHECK(logged("section: policy=verified-only"), "policy: preserve a client override");
    read(R"({"policy":"verified-only","server":{"policy":"ask"}})", KILN_SIDE_SERVER);
    CHECK(logged("section: policy=ask"), "policy: allow an explicit ask override");
    read(R"({"native":{"policy":"verified-only"}})", KILN_SIDE_CLIENT);
    kiln::allow_unverified_session();
    CHECK(!kiln::config().policy_any() && kiln::config().unverified_allowed && kiln::config().native_policy == kiln::NativePolicy::Always,
          "policy: native mods use the allowed unverified session");
    read(R"({"native":{"policy":"never"}})", KILN_SIDE_SERVER);
    kiln::allow_unverified_session();
    CHECK(kiln::config().native_policy == kiln::NativePolicy::Never, "policy: an unverified session preserves native never");
    std::filesystem::remove_all(t_paths.kiln);
    t_paths.kiln = old;
}

// kiln/unverified-start.json: the launcher's Continue on its unverified-build question, for the next start's core
// (config.cpp launcher_allowed_unverified, boot.cpp asks it on the client). Read and deleted whenever it is there; it
// counts only for this exe's sha256 (any case) and this launch's command-line nonce, at most 10 minutes old
// and at most 60 s ahead (play-once.ini's rule),
// and a file Kiln cannot delete never counts (it would answer every later start).
void launcher_answer(const std::filesystem::path& dir) {
    const auto old = t_paths.kiln;
    t_paths.kiln = dir / "launcher-answer";
    std::filesystem::remove_all(t_paths.kiln);
    std::filesystem::create_directories(t_paths.kiln);
    const auto file = t_paths.kiln / "unverified-start.json";
    const std::string sha(64, 'c'), nonce(32, 'a');
    const long long now = static_cast<long long>(std::time(nullptr));
    const auto put = [](const std::string& build, long long created) {
        return R"({"build":")" + build + R"(","created":)" + std::to_string(created) + R"(,"nonce":")" + std::string(32, 'a') + "\"}";
    };
    // what the reader answers for `text`, and whether the file is still there after it
    const auto answer = [&](const std::string& text, const std::string& nonce = std::string(32, 'a')) {
        write(file, text.c_str());
        const bool yes = kiln::launcher_allowed_unverified(sha, nonce);
        return std::pair{yes, std::filesystem::exists(file)};
    };
    using R = std::pair<bool, bool>;
    CHECK(!kiln::launcher_allowed_unverified(sha, nonce), "launcher answer: no file, no answer");
    CHECK(answer(put(sha, now), "") == R(false, false), "launcher answer: a leftover file without a launch nonce cannot confirm Steam Play");
    CHECK(answer(put(sha, now), std::string(32, 'b')) == R(false, false), "launcher answer: another launch's nonce never confirms this one");
    CHECK(answer(R"({"build":")" + sha + R"(","created":)" + std::to_string(now) + "}") == R(false, false),
          "launcher answer: an old-format file has no launch binding and is ignored");
    CHECK(answer(put(sha, now)) == R(true, false), "launcher answer: this build, written now: yes, and the file is gone");
    CHECK(!kiln::launcher_allowed_unverified(sha, nonce), "launcher answer: one start only");
    std::string upper = sha;
    for (char& c : upper) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    CHECK(answer(put(upper, now - 590)) == R(true, false), "launcher answer: upper-case hex, 590 s old: yes");
    CHECK(answer(put(sha, now + 30)) == R(true, false), "launcher answer: 30 s ahead (another clock): yes");
    CHECK(answer(put(std::string(64, 'd'), now)) == R(false, false), "launcher answer: another build: no, and deleted");
    CHECK(answer(put(sha, now - 601)) == R(false, false), "launcher answer: older than 10 minutes: no, and deleted");
    CHECK(answer(put(sha, now + 120)) == R(false, false), "launcher answer: 2 minutes ahead: no, and deleted");
    CHECK(answer(put(sha, std::numeric_limits<long long>::min())) == R(false, false) &&
              answer(put(sha, std::numeric_limits<long long>::max())) == R(false, false),
          "launcher answer: the extreme times: no, and deleted (UBSan: no overflow)");
    CHECK(answer("{") == R(false, false), "launcher answer: not JSON: no, and deleted");
    CHECK(answer(R"({"build":")" + sha + R"("})") == R(false, false), "launcher answer: no created: no, and deleted");
    CHECK(answer(R"({"created":)" + std::to_string(now) + "}") == R(false, false), "launcher answer: no build: no, and deleted");
    CHECK(answer(R"({"build":")" + sha.substr(0, 8) + R"(","created":)" + std::to_string(now) + "}") == R(false, false),
          "launcher answer: a short hash is no build: no, and deleted");
#ifndef _WIN32
    if (geteuid() != 0) {  // root deletes from a read-only folder
        write(file, put(sha, now).c_str());
        std::filesystem::permissions(t_paths.kiln, std::filesystem::perms::owner_read | std::filesystem::perms::owner_exec);
        const bool yes = kiln::launcher_allowed_unverified(sha, nonce);
        std::filesystem::permissions(t_paths.kiln, std::filesystem::perms::owner_all);
        CHECK(!yes && std::filesystem::exists(file), "launcher answer: a file Kiln cannot delete never counts");
    }
#endif
    std::filesystem::remove_all(t_paths.kiln);
    t_paths.kiln = old;
}

void record_holds(const std::filesystem::path& dir) {
    namespace gates = kiln::gates;
    Loaded x;
    sigdb::init_code();  // a second test image in this process; code()'s once_flag has already run
    t_tick = t_lifecycle = true;
    static const gates::Gate empty[] = {{nullptr, nullptr, 0}};
    const std::string sha(64, 'a');
    const std::string fuel_why = "the game changed how fuel burns on this build; Kiln has not re-checked it yet";
    const std::string aggro_why = "enemy aggro moved in this game build; mods cannot set targets until Kiln re-checks it";
    t_paths.sigdb = dir / "holds-sigdb";
    std::filesystem::create_directories(t_paths.sigdb / "builds" / "server");
    std::filesystem::create_directories(t_paths.sigdb / "builds" / "client");
    const auto record = t_paths.sigdb / "builds" / "server" / (sha + ".json");
    const auto put = [&](const std::filesystem::path& file, const std::string& side, const std::string& holds) {
        const std::string text = R"({"sha256":")" + sha + R"(","side":")" + side +
                                 R"(","record":2,"verified":true,"note":"lab-verified on this exe")" +
                                 (holds.empty() ? std::string() : ",\"holds\":" + holds) + "}";
        write(file, text.c_str());
    };
    put(record, "server",
        R"([{"feature":"items.fuel","reason":")" + fuel_why + R"("},)"
        R"({"feature":"no.such.feature","reason":"a name the definitions do not have"},)"
        R"({"capability":"ai.target","reason":")" + aggro_why + R"("},)"
        R"({"capability":"tick.wait_jobs","reason":"a capability hold that names a sigdb feature"}])");

    // an older core reads "verified" and "note" only: the record with holds is still a verified record
    std::string note;
    CHECK(kiln::build_verified(KILN_SIDE_SERVER, sha, &note) && note == "lab-verified on this exe",
          "holds: the verified reader (all an older core reads) still says verified, with the note (%s)", note.c_str());

    // boot's order: the gate configured, the record read, capability holds, the resolve, feature holds, the rows
    reset();
    gates::use_list_for_tests(empty);
    gates::configure(KILN_SIDE_SERVER, false, {});
    clear_log();
    const std::vector<kiln::BuildHold> holds = kiln::build_holds(KILN_SIDE_SERVER, sha);
    CHECK(holds.size() == 4 && holds[0].name == "items.fuel" && !holds[0].capability && holds[0].reason == fuel_why &&
              holds[1].name == "no.such.feature" && holds[2].name == "ai.target" && holds[2].capability &&
              holds[3].name == "tick.wait_jobs" && holds[3].capability && !logged("hold"),
          "holds: the record's list is read in its order, each with its kind (%zu)", holds.size());
    gate_holds(holds, {});
    CHECK(gates::is_held("ai.target") && kiln_caps_held(T, ks("ai.target")) == 1 && !gates::is_held("items.fuel"),
          "holds: a capability hold is held before the resolve (early plugins, service init see it)");
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    CHECK(sigdb::feature("items.fuel") && sigdb::feature("net.kick") && sigdb::feature("tick.wait_jobs"),
          "holds: every feature resolved");
    const std::vector<kiln::BuildHold> applied = sigdb::set_holds(holds);
    gate_holds(holds, applied);
    caps::core_rows(true, true, "");
    CHECK(applied.size() == 2 && applied[0].name == "items.fuel" && applied[1].name == "tick.wait_jobs" &&
              !applied[1].capability,
          "holds: sigdb applies the feature hold and the capability hold that names a feature (%zu)", applied.size());

    std::string why;
    CHECK(!sigdb::feature("items.fuel") && !sigdb::any_feature("items.fuel") && sigdb::held("items.fuel", &why) &&
              why == fuel_why && gates::is_held("items.fuel"),
          "holds: a held feature whose names resolved is off (sigdb, KilnApi.feature), with the record's reason (%s)",
          why.c_str());
    CHECK(!sigdb::feature("tick.wait_jobs") && sigdb::held("tick.wait_jobs", nullptr),
          "holds: a capability hold naming a sigdb feature holds the feature too (the safe side)");
    CHECK(sigdb::feature("net.kick") && sigdb::feature("tick") && !sigdb::held("net.kick", nullptr) &&
              !gates::is_held("net.kick"),
          "holds: a feature the record does not hold is unchanged");
    const auto failed = sigdb::failed_features();
    CHECK(std::count(failed.begin(), failed.end(), "items.fuel") == 1 &&
              std::count(failed.begin(), failed.end(), "net.kick") == 0,
          "holds: the held feature is in failed_features once, an unheld one is not");
    std::string piece, text;
    CHECK(!sigdb::feature_problem("items.fuel", &piece, &text, nullptr),
          "holds: feature_problem still says only what did not resolve (nothing here)");
    CHECK(!sigdb::held("no.such.feature", nullptr) && !gates::is_held("no.such.feature") && !sigdb::feature("no.such.feature"),
          "holds: a feature hold whose name is no feature of the definitions holds nothing");
    size_t n = 0;
    CHECK(logged("no.such.feature", &n) && n == 1 && logged("ignored"),
          "holds: that name is one kiln.log warning");
    CHECK(logged("hold: feature items.fuel is off on this game build: " + fuel_why, &n) && n == 1,
          "holds: kiln.log names the feature hold once, with its reason (%zu)", n);
    CHECK(logged("hold: capability ai.target is off on this game build: " + aggro_why, &n) && n == 1,
          "holds: and the capability hold once, although boot handed the set twice (%zu)", n);
    CHECK(logged("tick.wait_jobs is off on this game build", &n) && n == 1 && logged("held as a feature"),
          "holds: a capability hold that names a feature is named once, and the warning says it is held as a feature");

    const Got fuel = get("items.fuel");
    CHECK(fuel.rc == KILN_OK && fuel.state == U && fuel.reason == KILN_CAP_REASON_POLICY &&
              fuel.text == held_text(fuel_why),
          "holds: the feature's row is unavailable, policy, with the record's reason (%u %u '%s')", fuel.state,
          fuel.reason, fuel.text.c_str());
    const Got aggro = get("ai.target");
    CHECK(aggro.rc == KILN_OK && aggro.state == U && aggro.reason == KILN_CAP_REASON_POLICY &&
              aggro.text == held_text(aggro_why),
          "holds: a held capability row nobody reports yet has its row, unavailable, policy, the reason ('%s')",
          aggro.text.c_str());
    CHECK(kiln_caps_held(T, ks("items.fuel")) == 1 && kiln_caps_held(T, ks("ai.target")) == 1 &&
              kiln_caps_held(T, ks("net.kick")) == 0,
          "holds: kiln_caps_held (the gate contract a service checks before its hooks) is true for both kinds");
    CHECK(is("net.kick", A, 0) && is("tick", A, 0) && is("world.lifecycle", A, 0),
          "holds: the rows of features it does not hold stay available");
    CHECK(get("no.such.feature").rc == KILN_ERR_NOT_FOUND, "holds: an ignored name gets no row");
    // whatever a service reports for the name, the held row is what a reader sees
    const KilnOwner svc = owner("service:kiln-world.dll");
    CHECK(rep(svc, "items.fuel", A, KILN_CAP_REASON_NONE, "v5") == KILN_OK && rep(svc, "ai.target", A, 0, "v3") == KILN_OK &&
              is("items.fuel", U, KILN_CAP_REASON_POLICY) && get("items.fuel").text == held_text(fuel_why) &&
              is("ai.target", U, KILN_CAP_REASON_POLICY) && get("ai.target").text == held_text(aggro_why),
          "holds: a service's 'available' for a held feature or row does not show");
    CHECK(rep(svc, "ai.target", U, KILN_CAP_REASON_SYMBOL_MISSING, "its own words") == KILN_OK &&
              get("ai.target").text == held_text(aggro_why),
          "holds: nor does a service's own 'unavailable' text: the core's report shows first");
    revoke(svc);
    CHECK(is("ai.target", U, KILN_CAP_REASON_POLICY), "holds: the held row stays when the reporting service goes");
    // a refresh of the tick rows rebuilds every feature row: the held one stays held
    t_tick = false;
    CHECK(is("tick", U, KILN_CAP_REASON_FAULTED) && get("items.fuel").text == held_text(fuel_why) &&
              is("tick.wait_jobs", U, KILN_CAP_REASON_POLICY),
          "holds: a tick refresh keeps the held rows");
    t_tick = true;
    // kiln.json "preview" lifts the list's rows, never a build hold
    gates::configure(KILN_SIDE_SERVER, true, {});
    CHECK(gates::is_held("items.fuel") && gates::is_held("ai.target"), "holds: \"preview\": true does not lift them");
    gates::configure(KILN_SIDE_SERVER, false, {"ai.target", "items.fuel"});
    CHECK(gates::is_held("items.fuel") && gates::is_held("ai.target"), "holds: nor does naming them");
    gates::configure(KILN_SIDE_SERVER, false, {});
    // policy any on a record that is not verified: the same rows
    caps::core_rows(true, false, "");
    CHECK(get("items.fuel").text == held_text(fuel_why) && is("net.kick", A, 0) && is("ai.target", U, KILN_CAP_REASON_POLICY),
          "holds: policy any (an unverified record) holds them too");

    // the report: "features" stays what resolved, "held" says what the record holds
    const auto report = dir / "holds-report.json";
    sigdb::write_report(report);
    {
        std::ifstream in(report);
        const auto doc = nlohmann::json::parse(in);
        CHECK(doc["features"]["items.fuel"] == true && doc.contains("held") && doc["held"].size() == 2 &&
                  doc["held"]["items.fuel"] == fuel_why,
              "holds: sigdb-report.json keeps the resolve in \"features\" and lists the feature holds under \"held\"");
    }
    std::filesystem::remove(report);

    // a hold never turns anything on: a feature that does not resolve stays off, held or not
    reset();
    resolve_with(dir, "0F 0B 0F 0B 0F 0B");  // root does not match: items.fuel unresolved
    gate_holds(holds, sigdb::set_holds(holds));
    caps::core_rows(true, true, "");
    CHECK(!sigdb::feature("items.fuel") && is("items.fuel", U, KILN_CAP_REASON_POLICY) &&
              get("items.fuel").text == held_text(fuel_why),
          "holds: an unresolved held feature is off, with the record's reason");
    reset();
    gate_holds({}, sigdb::set_holds({}));
    caps::core_rows(true, true, "");
    CHECK(!sigdb::feature("items.fuel") && is("items.fuel", U, KILN_CAP_REASON_SYMBOL_MISSING) &&
              !sigdb::held("items.fuel", nullptr) && !gates::is_held("items.fuel") && get("ai.target").rc == KILN_ERR_NOT_FOUND,
          "holds: without them it is off for its missing symbol, never on, and the row the hold made is gone");
    const auto off = sigdb::failed_features();
    CHECK(std::count(off.begin(), off.end(), "items.fuel") == 1, "holds: listed once as failed either way");

    // a malformed list holds what it can name (a bare name too); a missing reason still holds (the safe side)
    put(record, "server",
        R"([{"feature":"items.fuel"},{"reason":"no name"},"net.kick",{"feature":"","reason":"empty"},)"
        R"({"feature":7,"reason":"a number"},{"feature":"tick","reason":"first reason"},)"
        R"({"feature":"tick","reason":"second reason"},)"
        R"({"feature":"world.lifecycle","capability":"camera.fov","reason":"both keys"}])");
    clear_log();
    auto partial = kiln::build_holds(KILN_SIDE_SERVER, sha);
    CHECK(partial.size() == 5 && partial[0].name == "items.fuel" && !partial[0].reason.empty() &&
              partial[1].name == "net.kick" && !partial[1].capability && !partial[1].reason.empty() &&
              partial[2].name == "tick" && partial[2].reason == "first reason" && partial[3].name == "world.lifecycle" &&
              !partial[3].capability && partial[4].name == "camera.fov" && partial[4].capability,
          "holds: every name an entry gives is held once, the first entry of a name stays, a missing reason gets the "
          "default (%zu)", partial.size());
    CHECK(logged("holds[0]") && logged("holds[1]") && logged("holds[2]") && logged("holds[3]") && logged("holds[4]") &&
              !logged("holds[5]") && logged("holds[6]") && logged("holds[7]"),
          "holds: each entry it cannot read as written is a warning naming its index");
    put(record, "server", R"({"feature":"items.fuel","reason":"an object, not a list"})");
    clear_log();
    CHECK(kiln::build_holds(KILN_SIDE_SERVER, sha).empty() && logged("not a list"),
          "holds: a \"holds\" that is not a list holds nothing, with a warning");
    put(record, "server", "");
    clear_log();
    CHECK(kiln::build_holds(KILN_SIDE_SERVER, sha).empty() && !logged("hold"),
          "holds: a record without holds holds nothing, silently");
    CHECK(kiln::build_holds(KILN_SIDE_SERVER, std::string(64, 'b')).empty() && !logged("hold"),
          "holds: no record for the exe, no holds, silently");
    put(record, "client", R"([{"feature":"items.fuel","reason":"r"}])");
    clear_log();
    CHECK(kiln::build_holds(KILN_SIDE_SERVER, sha).empty() && logged("other side"),
          "holds: a record for the other side holds nothing, with a warning");
    write(record, "{ not json");
    clear_log();
    CHECK(kiln::build_holds(KILN_SIDE_SERVER, sha).empty() && logged("unreadable"),
          "holds: an unreadable record holds nothing, with a warning (under policy any the boot line would not say it)");
    // the client side reads builds/client
    put(t_paths.sigdb / "builds" / "client" / (sha + ".json"), "client", R"([{"capability":"camera.fov","reason":"c"}])");
    const auto client = kiln::build_holds(KILN_SIDE_CLIENT, sha);
    CHECK(client.size() == 1 && client[0].name == "camera.fov" && client[0].capability && client[0].reason == "c",
          "holds: a client reads its own record's holds");
    // a name that is no capability name is skipped by the gate
    clear_log();
    gates::set_build_holds({{"bad name!", "r", "capability"}, {"ok.name", "r", "capability"}});
    CHECK(!gates::is_held("bad name!") && gates::is_held("ok.name") && logged("no capability name"),
          "holds: the gate skips a name kiln.caps could not show, with a warning");

    gates::set_build_holds({});
    sigdb::set_holds({});
    gates::use_list_for_tests(nullptr);  // as client_gate left it
    gates::configure(KILN_SIDE_SERVER, false, {});
    reset();
    std::filesystem::remove_all(t_paths.sigdb);
    t_paths.sigdb.clear();
}

// Since 0.2.0-dev.32.15 (pr-q3): kiln.hooks refused an entry detour on a symbol (sigdb::hold_at: not where a function
// starts on this build). The features of the refused link's own definitions that name it are held for the session:
// Kiln's when Kiln's link was refused, the mod's fragment when a mod's was (never Kiln's). Their rows follow once
// kiln.caps is told (features_changed, fragment_rows): unavailable for policy with the hold's text, so
// Capability.IsHeld is true, as for the build record's holds. Before the rows are built there is nothing to follow.
void session_holds(const std::filesystem::path& dir) {
    Loaded x;
    sigdb::init_code();  // a second test image in this process; code()'s once_flag has already run
    reset();
    t_tick = t_lifecycle = true;
    resolve_with(dir, "48 B8 ?? ?? ?? ?? ?? ?? ?? ?? E8 {helper:rel32}");
    caps::features_changed({"items.fuel"});  // no rows yet: nothing to follow, nothing made
    CHECK(get("items.fuel").rc == KILN_ERR_NOT_FOUND, "session: before the rows are built, no row is made");
    caps::core_rows(true, true, "");
    // a mod's fragment with a described symbol at the address of Kiln's "tail" (kFunc + 15)
    const auto file = dir / "s-client.json";
    write(file, R"({"format":1,"symbols":{
      "s/Tail":{"find":[{"pattern":"8B 81 ?? ?? ?? ?? C3"}],
                "sig":{"ret":"u32","args":[{"name":"self","type":"ptr"}],"abi":{"reads":["rcx"],"stack":[],"ret":"rax"}}}
    },"features":{"s/uses":{"symbols":["s/Tail"]}}})");
    sigdb::FragmentSummary fs;
    std::string err;
    constexpr KilnOwner kMod = 42;  // the mod that loaded fragment "s"
    CHECK(sigdb::load_fragment("s", file, {}, &fs, &err, kMod), "session: a fragment loads (%s)", err.c_str());
    caps::fragment_rows("s");
    CHECK(is("items.fuel", A, 0) && is("net.kick", A, 0) && is("tick", A, 0) && is("sig/s/Tail", A, 0) && is("s/uses", A, 0),
          "session: everything is available first");
    clear_log();
    const uintptr_t base = kiln::test_image.base;
    const std::string why = "root: rva 0x1010 is 0x5 bytes into the function at rva 0x100b, not where a function starts";
    const sigdb::SessionHolds h = sigdb::hold_at(base + TestPe::kFunc, why, true, 0);
    CHECK((h.features == std::vector<std::string>{"items.fuel"}) && h.fragments.empty(),
          "session: the hold names Kiln's feature that needs the symbol (%zu, %zu)", h.features.size(), h.fragments.size());
    CHECK(is("items.fuel", A, 0), "session: the row stays until kiln.caps is told");
    caps::features_changed(h.features);
    CHECK(is("items.fuel", U, KILN_CAP_REASON_POLICY) && get("items.fuel").text == held_text(why) && is("net.kick", A, 0),
          "session: the held feature's row is unavailable for policy with the hold's text, the others stay (got '%s')",
          get("items.fuel").text.c_str());
    CHECK(!sigdb::feature("items.fuel") && !sigdb::any_feature("items.fuel") && !sigdb::failed_features().empty(),
          "session: sigdb answers false for it");
    size_t lines = 0;
    CHECK(logged("hold: feature items.fuel is off for this session: " + why, &lines) && lines == 1,
          "session: kiln.log names the hold once");

    // at "tail": a symbol of Kiln's and a mod's described symbol at one address. Only the refused link's own definitions
    // are held: a mod with no fragment there holds nothing, Kiln's link holds Kiln's four features (not the mod's), the
    // mod's link holds its fragment's (not Kiln's)
    const std::string tail_why = "tail: rva 0x101f is 0xf bytes into the function at rva 0x1010";
    const uintptr_t tail = base + TestPe::kFunc + 15;
    const sigdb::SessionHolds stranger = sigdb::hold_at(tail, tail_why, false, kMod + 1);
    CHECK(stranger.features.empty() && stranger.fragments.empty() && sigdb::feature("tick") && sigdb::any_feature("s/uses"),
          "session: another mod's link (no fragment of its own there) holds nothing, neither Kiln's nor the mod's");
    sigdb::SessionHolds t = sigdb::hold_at(tail, tail_why, true, 0);
    std::sort(t.features.begin(), t.features.end());
    CHECK((t.features == std::vector<std::string>{"net.kick", "tick", "tick.wait_jobs", "world.lifecycle"}) &&
              t.fragments.empty() && sigdb::any_feature("s/uses"),
          "session: Kiln's refused link holds Kiln's features that name the symbol, not the mod's (%zu, %zu)",
          t.features.size(), t.fragments.size());
    caps::features_changed(t.features);
    caps::fragment_rows("s");
    CHECK(is("tick", U, KILN_CAP_REASON_POLICY) && get("tick").text == held_text(tail_why) && is("sig/s/Tail", A, 0) &&
              is("s/uses", A, 0),
          "session: Kiln's rows are held, the mod's stay (got '%s')", get("sig/s/Tail").text.c_str());
    const std::string mod_why = "s/Tail: rva 0x101f is 0xf bytes into the function at rva 0x1010";
    const sigdb::SessionHolds m = sigdb::hold_at(tail, mod_why, false, kMod);
    CHECK(m.features.empty() && (m.fragments == std::vector<std::string>{"s"}),
          "session: the mod's refused link holds its own fragment's features only (%zu, %zu)", m.features.size(),
          m.fragments.size());
    for (const std::string& id : m.fragments) caps::fragment_rows(id);
    CHECK(is("sig/s/Tail", U, KILN_CAP_REASON_POLICY) && get("sig/s/Tail").text == held_text(mod_why) &&
              is("s/uses", U, KILN_CAP_REASON_POLICY) && !sigdb::any_feature("s/uses") && get("tick").text == held_text(tail_why),
          "session: the mod's rows are held with its link's reason (got '%s')", get("sig/s/Tail").text.c_str());
    // Kiln's own features, held by no Kiln link, stay on whatever a mod's link does: a mod with no fragment, linking
    // where Kiln's "root" is, holds nothing (items.fuel is held above by Kiln's own link)
    const sigdb::SessionHolds mod_on_kiln = sigdb::hold_at(base + TestPe::kFunc, why, false, kMod);
    CHECK(mod_on_kiln.features.empty() && mod_on_kiln.fragments.empty(),
          "session: a mod's link on a place only Kiln's definitions name holds nothing");
    clear_log();
    const sigdb::SessionHolds again = sigdb::hold_at(base + TestPe::kFunc, "another reason", true, 0);
    const sigdb::SessionHolds nowhere = sigdb::hold_at(base + 1, why, true, 0);
    CHECK(again.features.empty() && again.fragments.empty() && nowhere.features.empty() && nowhere.fragments.empty() &&
              !logged("hold: feature") && get("items.fuel").text == held_text(why),
          "session: holding again, or where no symbol is, changes nothing and logs nothing");
    sigdb::set_holds({});
    CHECK(!sigdb::feature("items.fuel"), "session: the record's holds replaced, the session's stay");

    // the fragment loaded again by another owner (a mod reloaded): a new resolve without the holds, and it is the new
    // owner's
    caps::fragment_gone("s");
    CHECK(sigdb::load_fragment("s", file, {}, &fs, &err, kMod + 2), "session: the fragment loads again (%s)", err.c_str());
    const sigdb::SessionHolds old_owner = sigdb::hold_at(tail, mod_why, false, kMod);
    CHECK(old_owner.fragments.empty() && sigdb::any_feature("s/uses"),
          "session: after a reload by another owner, the first owner's link holds nothing of it");
    const sigdb::SessionHolds new_owner = sigdb::hold_at(tail, mod_why, false, kMod + 2);
    CHECK((new_owner.fragments == std::vector<std::string>{"s"}) && !sigdb::any_feature("s/uses"),
          "session: the new owner's link holds it");
    sigdb::unload_fragment("s");
    CHECK(sigdb::hold_at(tail, mod_why, false, kMod + 2).fragments.empty(), "session: an unloaded fragment is held by no one");
    std::filesystem::remove(file);
    reset();
}

// The build record's "qualified" (config.h build_qualifications, docs/kiln/sigport.md "Qualified on this build", since
// 0.2.0-dev.32.15): what Kiln qualified on that exe, by name, as data instead of a list of exe hashes in a service.
// Read whatever "verified" says; what is not as written qualifies nothing (the safe side), with a warning.
void record_qualifications(const std::filesystem::path& dir, const std::filesystem::path& repo_sigdb) {
    const std::string sha(64, 'a');
    t_paths.sigdb = dir / "qualified-sigdb";
    std::filesystem::create_directories(t_paths.sigdb / "builds" / "server");
    std::filesystem::create_directories(t_paths.sigdb / "builds" / "client");
    const auto record = t_paths.sigdb / "builds" / "server" / (sha + ".json");
    const auto put = [&](const std::filesystem::path& file, const std::string& side, const std::string& qualified,
                         bool verified = true) {
        const std::string text = R"({"sha256":")" + sha + R"(","side":")" + side + R"(","record":2,"verified":)" +
                                 (verified ? "true" : "false") + R"(,"note":"lab-verified on this exe")" +
                                 (qualified.empty() ? std::string() : ",\"qualified\":" + qualified) + "}";
        write(file, text.c_str());
    };
    const std::string pair = std::string(64, 'c') + "/" + std::string(64, 'd');
    put(record, "server",
        R"({"build.filtered_terrain":{"level":"lab","date":"2026-11-11","evidence":"measured on this exe"},)"
        R"("markers.map_pair":{"level":"static","date":"2026-12-03","evidence":"its client's catalog","with":[")" + pair +
            R"(","c2/d1"]}})");
    std::string note;
    CHECK(kiln::build_verified(KILN_SIDE_SERVER, sha, &note) && note == "lab-verified on this exe",
          "qualified: the verified reader (all an older core reads) still says verified, with the note (%s)", note.c_str());
    clear_log();
    auto q = kiln::build_qualifications(KILN_SIDE_SERVER, sha);
    CHECK(q.size() == 2 && q[0].name == "build.filtered_terrain" && q[0].level == "lab" && q[0].with.empty() &&
              q[1].name == "markers.map_pair" && q[1].level == "static" && q[1].with.size() == 2 && q[1].with[0] == pair &&
              q[1].with[1] == "c2/d1" && !logged("qualified"),
          "qualified: the record's entries, by name, each with its level and values (%zu)", q.size());
    // under policy any an unverified record qualifies the same: the services that need a verified build ask for it
    put(record, "server", R"({"tools.presentation":{"level":"static","date":"2026-12-03","evidence":"e"}})", false);
    q = kiln::build_qualifications(KILN_SIDE_SERVER, sha);
    CHECK(q.size() == 1 && q[0].name == "tools.presentation", "qualified: read whatever \"verified\" says");
    // the safe side: what is not as written qualifies nothing, one warning per entry; the others stay
    put(record, "server",
        R"({"ok.name":{"level":"seen","date":"2026-12-03","evidence":"e"},)"
        R"("bad.level":{"level":"great","date":"2026-12-03","evidence":"e"},)"
        R"("no.level":{"date":"2026-12-03","evidence":"e"},)"
        R"("bad.with":{"level":"lab","with":"c2/d1"},)"
        R"("bad.value":{"level":"lab","with":["c2/d1",7]},)"
        R"("empty.value":{"level":"lab","with":[""]},)"
        R"("slash/name":{"level":"lab"},)"
        R"("bare.level":"lab",)"
        R"("":{"level":"lab"}})");
    clear_log();
    q = kiln::build_qualifications(KILN_SIDE_SERVER, sha);
    CHECK(q.size() == 1 && q[0].name == "ok.name" && q[0].level == "seen",
          "qualified: an entry that is not as written qualifies nothing; a good one still does (%zu)", q.size());
    size_t n = 0;
    CHECK(logged("qualifies nothing", &n) && n == 8 && logged("bad.level") && logged("bad.value") && logged("slash/name"),
          "qualified: each such entry is one kiln.log warning naming it (%zu)", n);
    // a name given twice (JSON would keep the last) is ambiguous: neither qualifies, one warning; the others still do
    put(record, "server",
        R"({"twice.name":{"level":"lab","date":"2026-12-03","evidence":"e"},)"
        R"("ok.name":{"level":"seen","date":"2026-12-03","evidence":"e"},)"
        R"("twice.name":{"level":"static","date":"2026-12-03","evidence":"e"}})");
    clear_log();
    q = kiln::build_qualifications(KILN_SIDE_SERVER, sha);
    n = 0;
    CHECK(q.size() == 1 && q[0].name == "ok.name" && logged("given twice", &n) && n == 1 && logged("twice.name"),
          "qualified: a name given twice qualifies nothing, one warning; the others still do (%zu, %zu)", q.size(), n);
    // "qualified" itself given twice: nothing at all
    write(record, (R"({"sha256":")" + sha + R"(","side":"server","qualified":{"ok.name":{"level":"lab"}},)"
                   R"("qualified":{"other.name":{"level":"lab"}}})").c_str());
    clear_log();
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, sha).empty() && logged("gives \"qualified\" twice"),
          "qualified: a record that gives \"qualified\" twice qualifies nothing, with a warning");
    // the same names elsewhere in the record (another section's keys, an entry's own) are no duplicates
    write(record, (R"({"sha256":")" + sha + R"(","side":"server","features":{"ok.name":true},)"
                   R"("qualified":{"ok.name":{"level":"lab","with":["a/b"]},"level":{"level":"lab"}}})").c_str());
    clear_log();
    q = kiln::build_qualifications(KILN_SIDE_SERVER, sha);
    CHECK(q.size() == 2 && !logged("twice"), "qualified: a name used in another section is no duplicate (%zu)", q.size());
    put(record, "server", R"([{"name":"ok.name","level":"lab"}])");
    clear_log();
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, sha).empty() && logged("not an object"),
          "qualified: a \"qualified\" that is not an object qualifies nothing, with a warning");
    put(record, "server", "");
    clear_log();
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, sha).empty() && !logged("qualif"),
          "qualified: a record without it qualifies nothing, silently");
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, std::string(64, 'b')).empty() && !logged("qualif"),
          "qualified: no record for the exe qualifies nothing, silently");
    put(record, "client", R"({"ok.name":{"level":"lab"}})");
    clear_log();
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, sha).empty() && logged("other side"),
          "qualified: a record for the other side qualifies nothing, with a warning");
    write(record, R"({"sha256":"bbbb","side":"server","qualified":{"ok.name":{"level":"lab"}}})");
    clear_log();
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, sha).empty() && logged("another exe"),
          "qualified: a record naming another exe qualifies nothing, with a warning");
    write(record, "{ not json");
    clear_log();
    CHECK(kiln::build_qualifications(KILN_SIDE_SERVER, sha).empty() && logged("unreadable"),
          "qualified: an unreadable record qualifies nothing, with a warning");
    put(t_paths.sigdb / "builds" / "client" / (sha + ".json"), "client", R"({"npcspeech.close":{"level":"lab"}})");
    q = kiln::build_qualifications(KILN_SIDE_CLIENT, sha);
    CHECK(q.size() == 1 && q[0].name == "npcspeech.close", "qualified: a client reads its own record's");
    std::filesystem::remove_all(t_paths.sigdb);

    // The repository's records: the seven exact-build lists of 0.2.0-dev.32.15 (terrain carve, tool presentation, tool
    // wear, the markers' build pairs, SET's tested builds and catalog targets, npcspeech's close, dllmod's binding) moved
    // into them. Each build qualifies exactly what its list named, and each markers pair is the (client exe, catalog)
    // a list row paired with it; a build no list named qualifies none of these names.
    if (repo_sigdb.empty()) return;
    t_paths.sigdb = repo_sigdb;
    const std::string s26430253 = "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
                      s27054986 = "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605",
                      s27094742 = "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956",
                      c26430625 = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77",
                      c27054636 = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c",
                      c27063612 = "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
                      c27093864 = "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33",
                      catalog = "a9d9390934bd614784fa9f82b2bed4eba6a9bad08cb78f262deb5810fda7cac9";
    static const char* const names[] = {"build.filtered_terrain", "tools.presentation", "items.tool_wear_debit",
                                        "markers.map_pair",      "set.game_build",     "set.combat_xp",
                                        "set.hit",               "npcspeech.close",    "dllmod.binding"};
    struct Want {
        uint32_t side;
        std::string sha;
        std::set<std::string> on;
        std::vector<std::string> pairs;  // markers.map_pair's "with"
    };
    const std::set<std::string> server_on = {"build.filtered_terrain", "tools.presentation", "items.tool_wear_debit",
                                             "markers.map_pair", "set.game_build", "set.combat_xp"};
    const std::vector<std::string> new_clients = {c27054636 + "/" + catalog, c27063612 + "/" + catalog,
                                                  c27093864 + "/" + catalog};
    const std::vector<Want> want = {
        {KILN_SIDE_SERVER, s26430253, server_on, {c26430625 + "/" + catalog}},
        {KILN_SIDE_SERVER, s27054986, server_on, new_clients},
        {KILN_SIDE_SERVER, s27094742, server_on, new_clients},
        {KILN_SIDE_CLIENT, c26430625,
         {"build.filtered_terrain", "tools.presentation", "items.tool_wear_debit", "markers.map_pair", "set.game_build",
          "set.combat_xp", "set.hit", "npcspeech.close", "dllmod.binding"},
         {c26430625 + "/" + catalog}},
        {KILN_SIDE_CLIENT, c27054636, {"markers.map_pair"}, {c27054636 + "/" + catalog}},
        {KILN_SIDE_CLIENT, c27063612, {"markers.map_pair"}, {c27063612 + "/" + catalog}},
        {KILN_SIDE_CLIENT, c27093864, {"markers.map_pair"}, {c27093864 + "/" + catalog}},
    };
    for (const Want& w : want) {
        clear_log();
        const auto got = kiln::build_qualifications(w.side, w.sha);
        sigdb::set_qualifications(got);
        for (const char* name : names) {
            const bool on = w.on.count(name) > 0;
            CHECK(sigdb::feature(std::string("qualified/") + name) == on, "repo records: %s %.8s: %s is %s as its list had it",
                  w.side == KILN_SIDE_CLIENT ? "client" : "server", w.sha.c_str(), name, on ? "on" : "off");
        }
        std::vector<std::string> with;
        for (const auto& b : got)
            if (b.name == "markers.map_pair") with = b.with;
        // as sets: build_record.py writes the values sorted, the list had its own row order
        std::set<std::string> with_set(with.begin(), with.end()), want_set(w.pairs.begin(), w.pairs.end());
        CHECK(with.size() == w.pairs.size() && with_set == want_set,
              "repo records: %.8s pairs with exactly its list's (client exe, catalog) rows (%zu)", w.sha.c_str(), with.size());
        for (const std::string& p : w.pairs)
            CHECK(sigdb::feature("qualified/markers.map_pair/" + p), "repo records: %.8s answers its pair %.8s", w.sha.c_str(),
                  p.c_str());
        CHECK(!logged("qualifies nothing") && !logged("unreadable"), "repo records: %.8s reads without a warning",
              w.sha.c_str());
    }
    sigdb::set_qualifications({});
    t_paths.sigdb.clear();
}

void manifest_private_tables() {
    using namespace kiln;
    const uint32_t side = test_image.side;
    test_image.side = KILN_SIDE_SERVER;
    const auto ui = R"({"format":1,"sides":["client"],"services":["kiln.ui.hudpanels","kiln.internal.ui.hudpanels"]})";
    CHECK(caps::service_dll_other_side("kiln-ui.dll", ui) &&
              is("kiln.ui.hudpanels", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE),
          "manifest: a public HUD service appears on the other side");
    CHECK(get("kiln.internal.ui.hudpanels").rc == KILN_ERR_NOT_FOUND, "manifest: the private HUD provider stays private");
    test_image.side = side;
}

int main(int argc, char** argv) {
    if (argc != 2 && argc != 3) return 2;
    const std::filesystem::path dir = argv[1];
    const std::filesystem::path repo_sigdb = argc == 3 ? argv[2] : "";  // the repository's sigdb/ (its build records)
    static const kiln::gates::Gate empty_gates[] = {{nullptr, nullptr, 0}};
    kiln::gates::use_list_for_tests(empty_gates);  // the registry tests below supply their own rows
    rules();
    subscribers();
    reentrant_read_strings();
    core_rows(dir);
    manifest_private_tables();
    fragment_rows(dir);
    client_gate(dir);
    record_holds(dir);
    record_qualifications(dir, repo_sigdb);
    client_gate_threads();
    client_preview(dir);
    build_policy_config(dir);
    launcher_answer(dir);
    tasks_config(dir);
    // kiln.net's Steam peer-to-peer messages row
    steam_messages_row(dir);
    json_file();
    exit_keeps_rows();  // the file at a normal exit (since 0.2.0-dev.32.18)
    exit_plugins_report();  // ... and a plugin's own report in its on_unload
    writer();
    writer_retry();
    exit_keeps_file();  // the same through the exit path's last write, with the writer thread up
    idle_tick_fault(dir);
    session_holds(dir);  // last: the core's definitions keep its session holds
    return g_fail ? 1 : 0;
}
