// SPDX-License-Identifier: MIT
// Host tests of kiln.client.build_cursor (src/services/client_build_cursor.cpp): the layout check of the build's captures,
// the target's argument rules, begin/set/end/status and their refusals, one session for the client, the lazy install at
// the first begin (once, retried only for Again, final otherwise), the producer's write into client_cursor's frame (the
// 32.32 position, the normalised normal, material, set 1), the session ends (the mod's reason, the world, the owner, a
// faulting write), a target write in progress, and the producer's thread rules (it allocates nothing; a reader on another
// thread never applies a torn target). Run by test-client-build-cursor.sh (asan, tsan).
#include "services/client_build_cursor.h"

#include <sanitizer/allocator_interface.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <string>
#include <thread>
#include <tuple>
#include <vector>

namespace bc = kiln::build_cursor;
namespace {
int passed = 0, failed = 0;
void check(bool ok, const char* text, const std::string& detail = "") {
    std::printf("%s %s%s%s\n", ok ? "PASS" : "FAIL", text, detail.empty() ? "" : ": ", detail.c_str());
    ok ? ++passed : ++failed;
}

std::atomic<int64_t> g_now{1'000'000'000};
int64_t fake_clock() { return g_now.load(std::memory_order_relaxed); }

thread_local bool t_counting = false;
thread_local unsigned t_allocs = 0;
__attribute__((no_sanitize("address", "thread", "undefined"))) void on_malloc(const volatile void*, size_t) {
    if (t_counting) ++t_allocs;
}
__attribute__((no_sanitize("address", "thread", "undefined"))) void on_free(const volatile void*) {}

// The captures of clients 27054636, 27063612, 27093864 and 27234833 (26430625 uses 0x350, 0x378 and 0x374).
constexpr uint64_t kResult = 0x390, kValid = 0x28, kNormal = 0x18, kValidAt = 0x3b8, kMaterialAt = 0x3b4;

bc::Layout layout() {
    bc::Layout l{};
    bc::make_layout(kResult, kValid, kNormal, kValidAt, kMaterialAt, &l);
    return l;
}

// client_cursor's frame, as far as the result reaches.
struct Frame {
    alignas(16) uint8_t b[0x400]{};
    uintptr_t base() { return reinterpret_cast<uintptr_t>(b); }
    int64_t pos(int i) { int64_t v; std::memcpy(&v, b + kResult + 8 * i, 8); return v; }
    float normal(int i) { float v; std::memcpy(&v, b + kResult + kNormal + 4 * i, 4); return v; }
    uint8_t material() { return b[kMaterialAt]; }
    uint8_t valid() { return b[kResult + kValid]; }
};

std::atomic<bool> g_fault{false};
bool fake_copy(void*, uintptr_t dst, const void* src, size_t n) {
    if (g_fault.load()) return false;
    std::memcpy(reinterpret_cast<void*>(dst), src, n);
    return true;
}
const bc::Memory kMem{&fake_copy, nullptr};

constexpr KilnOwner kMod = 7, kOther = 9;
constexpr uint32_t kWorld = 3;
bc::Env env(uint32_t live = kWorld) { return {true, true, true, live}; }

bc::Install installs_ok(bc::Layout* l, const char**) {
    *l = layout();
    return bc::Install::Bound;
}
int g_again_calls = 0;
bc::Install installs_again(bc::Layout*, const char** why) {
    ++g_again_calls;
    *why = "threads could not be checked";
    return bc::Install::Again;
}
bc::Install installs_fail(bc::Layout*, const char** why) {
    *why = "the detour could not be written";
    return bc::Install::Failed;
}

void fresh(bc::Installer installer = &installs_ok) {
    bc::reset_for_tests();
    bc::set_clock_for_tests(&fake_clock);
    bc::set_installer(installer);
    bc::session_live(kWorld);
    g_fault.store(false);
}

KilnBuildCursorTarget target(double x, double y, double z, float nx = 0, float ny = 1, float nz = 0) {
    KilnBuildCursorTarget t{};
    t.size = sizeof t;
    t.flags = KILN_BUILD_CURSOR_TARGET_SET;
    t.position[0] = x;
    t.position[1] = y;
    t.position[2] = z;
    t.normal[0] = nx;
    t.normal[1] = ny;
    t.normal[2] = nz;
    return t;
}

KilnBuildCursorStatus status_of(KilnOwner owner, uint64_t session) {
    KilnBuildCursorStatus s{};
    s.size = sizeof s;
    bc::status(owner, session, &s);
    return s;
}

void layouts() {
    bc::Layout l{};
    check(bc::make_layout(kResult, kValid, kNormal, kValidAt, kMaterialAt, &l) == nullptr && l.result == 0x390 &&
              l.normal == 0x18 && l.material == 0x24 && l.valid == 0x28,
          "layout: the newer clients' captures give result 0x390, normal +0x18, material +0x24, set +0x28");
    check(bc::make_layout(0x350, 0x28, 0x18, 0x378, 0x374, &l) == nullptr && l.result == 0x350 && l.material == 0x24,
          "layout: client 26430625's captures (result 0x350)");
    check(bc::make_layout(kResult, kValid, kNormal, kValidAt + 1, kMaterialAt, &l) != nullptr,
          "layout: client_cursor's set byte must be the transform builder's (valid_at = result + valid)");
    check(bc::make_layout(0, kValid, kNormal, kValid, kMaterialAt, &l) != nullptr, "layout: a result at 0 is refused");
    check(bc::make_layout(0x10000, kValid, kNormal, 0x10000 + kValid, 0x10024, &l) != nullptr,
          "layout: a result outside the frame is refused");
    check(bc::make_layout(kResult, kValid, 0x10, kValidAt, kMaterialAt, &l) != nullptr,
          "layout: a normal over the 24-byte position is refused");
    check(bc::make_layout(kResult, kValid, kNormal, kValidAt, kResult + 0x20, &l) != nullptr,
          "layout: a material over the normal is refused");
    check(bc::make_layout(kResult, 0x24, kNormal, kResult + 0x24, kMaterialAt, &l) != nullptr,
          "layout: a set byte on the material is refused");
    check(bc::make_layout(kResult, kValid, kNormal, kValidAt, kResult, &l) != nullptr,
          "layout: a material at the result's start is refused");
}

void targets() {
    int64_t f[3];
    float n[3];
    auto t = target(1.5, -2.25, 1000.0);
    check(bc::target_ok(t, f, n) && f[0] == int64_t{3} << 31 && f[1] == -(int64_t{9} << 30) && f[2] == int64_t{1000} << 32,
          "target: metres become the game's 32.32 fixed point");
    t = target(0, 0, 0, 0, 0.995f, 0);
    check(bc::target_ok(t, f, n) && n[1] == 1.0f, "target: a normal within 1e-2 of unit length is normalised");
    t = target(0, 0, 0, 0, 0.98f, 0);
    check(!bc::target_ok(t, f, n), "target: a normal 2e-2 short of unit length is refused");
    t = target(0, 0, 0, 0, 0, 0);
    check(!bc::target_ok(t, f, n), "target: a zero normal is refused");
    t = target(std::nan(""), 0, 0);
    check(!bc::target_ok(t, f, n), "target: a NaN position is refused");
    t = target(2147483648.0, 0, 0);
    check(!bc::target_ok(t, f, n), "target: a position at 2^31 metres is refused (outside the fixed point)");
    const double edge = std::nextafter(2147483648.0, 0.0);
    t = target(edge, 0, -edge);
    check(bc::target_ok(t, f, n) && f[0] == INT64_MAX - 1023 && f[2] == INT64_MIN + 1024,
          "target: both representable doubles just inside the world range fit in 32.32");
    t = target(0, 0, 0, std::numeric_limits<float>::infinity(), 0, 0);
    check(!bc::target_ok(t, f, n), "target: an infinite normal is refused");
    t = target(0, 0, 0);
    t.reserved = 1;
    check(!bc::target_ok(t, f, n), "target: reserved not 0 is refused");
    t = target(0, 0, 0);
    t.flags |= 4;
    check(!bc::target_ok(t, f, n), "target: an unknown flag is refused");
    t = target(std::nan(""), 0, 0, 0, 0, 0);
    t.flags = 0;
    check(bc::target_ok(t, f, n), "target: without SET the fields are not looked at (a clear)");
}

void refusals() {
    fresh();
    uint64_t s = 0;
    check(bc::begin(env(), 0, &s) == KILN_ERR_INVALID_ARGUMENT, "begin: owner 0 is an invalid argument");
    check(bc::begin(env(), kMod, nullptr) == KILN_ERR_INVALID_ARGUMENT, "begin: no out is an invalid argument");
    bc::Env revoked = env();
    revoked.owner_alive = false;
    check(bc::begin(revoked, kMod, &s) == KILN_ERR_REVOKED, "begin: a revoked owner");
    bc::Env server = env();
    server.client_side = false;
    check(bc::begin(server, kMod, &s) == KILN_ERR_UNAVAILABLE, "begin: a dedicated server is unavailable");
    bc::Env idle = env();
    idle.hooks = false;
    check(bc::begin(idle, kMod, &s) == KILN_ERR_UNAVAILABLE, "begin: safe idle is unavailable");
    check(bc::begin(env(0), kMod, &s) == KILN_BUILD_CURSOR_ERR_STALE && bc::stats().installs == 0,
          "begin: no live client world is stale, and nothing is installed for it");
    bc::reset_for_tests();
    const char* why = nullptr;
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && !bc::usable(&why, nullptr) && why &&
              std::strstr(why, "client.build_cursor_query"),
          "begin: unavailable on a build without the query; usable() names the sigdb feature");

    fresh();
    check(bc::begin(env(), kMod, &s) == KILN_OK && s != 0, "begin: the first session");
    uint64_t s2 = 0;
    check(bc::begin(env(), kOther, &s2) == KILN_BUILD_CURSOR_ERR_BUSY && s2 == 0, "begin: a second owner is busy");
    check(bc::begin(env(), kMod, &s2) == KILN_BUILD_CURSOR_ERR_BUSY, "begin: the same owner again is busy too");
    auto t = target(1, 2, 3);
    check(bc::set(env(), kOther, s, &t) == KILN_BUILD_CURSOR_ERR_STALE, "set: another owner's session is stale");
    check(bc::set(env(), kMod, s + 1, &t) == KILN_BUILD_CURSOR_ERR_STALE, "set: another session id is stale");
    auto bad = target(1, 2, 3, 0, 0, 0);
    check(bc::set(env(), kMod, s, &bad) == KILN_ERR_INVALID_ARGUMENT, "set: a bad target is an invalid argument");
    auto shortt = target(1, 2, 3);
    shortt.size = sizeof shortt - 4;
    check(bc::set(env(), kMod, s, &shortt) == KILN_ERR_INVALID_ARGUMENT, "set: a short record is an invalid argument");
    check(bc::set(env(), 0, s, &t) == KILN_ERR_INVALID_ARGUMENT, "set: owner 0 is an invalid argument");
    check(bc::set(revoked, kMod, s, &t) == KILN_ERR_REVOKED, "set: a revoked owner");
    check(bc::set(server, kMod, s, &t) == KILN_ERR_UNAVAILABLE, "set: a dedicated server is unavailable");
    check(bc::set(env(), kMod, s, &t) == KILN_OK && status_of(kMod, s).has_target == 1, "set: the owner's own session");
    check(bc::set(env(), kMod, s, nullptr) == KILN_OK && status_of(kMod, s).has_target == 0, "set: NULL clears the target");
    check(bc::end(kOther, s, KILN_BUILD_CURSOR_END_CLOSED) == KILN_BUILD_CURSOR_ERR_STALE, "end: another owner is stale");
    check(bc::end(0, s, KILN_BUILD_CURSOR_END_CLOSED) == KILN_ERR_INVALID_ARGUMENT, "end: owner 0 is an invalid argument");
    KilnBuildCursorStatus st{};
    st.size = sizeof st - 1;
    check(bc::status(kMod, s, &st) == KILN_ERR_INVALID_ARGUMENT, "status: a short record is an invalid argument");
    check(status_of(kOther, s).state == KILN_BUILD_CURSOR_STATE_UNKNOWN, "status: another owner sees UNKNOWN");
    check(status_of(kMod, s).state == KILN_BUILD_CURSOR_STATE_ACTIVE && status_of(kMod, s).client_session == kWorld,
          "status: active, in the client world it began in");
    check(bc::end(kMod, s, 99) == KILN_OK && status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_CLOSED,
          "end: an unknown reason is CLOSED");
    check(bc::end(kMod, s, KILN_BUILD_CURSOR_END_CLOSED) == KILN_BUILD_CURSOR_ERR_STALE, "end: twice is stale");
    check(bc::begin(env(), kOther, &s2) == KILN_OK && s2 > s, "begin: after the end another owner may begin");
    check(status_of(kMod, s).state == KILN_BUILD_CURSOR_STATE_UNKNOWN, "status: an older session is UNKNOWN");
}

void lazy_install() {
    fresh(&installs_again);
    g_again_calls = 0;
    uint64_t s = 0;
    bool installed = true;
    check(bc::usable(nullptr, &installed) && !installed, "install: an installer waits; nothing is hooked at the start");
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && g_again_calls == 1, "install: Again refuses that begin");
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && g_again_calls == 1,
          "install: a begin within the retry time does not try again");
    g_now.fetch_add(bc::kInstallRetryNs);
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && g_again_calls == 2 && !bc::install_failed(),
          "install: the second attempt after the retry time");
    g_now.fetch_add(bc::kInstallRetryNs);
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && g_again_calls == 3 && bc::install_failed(),
          "install: the third Again is final");
    const char* why = nullptr;
    check(!bc::usable(&why, nullptr) && why && std::strstr(why, "threads"), "install: the reason is the last attempt's");
    g_now.fetch_add(bc::kInstallRetryNs);
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && g_again_calls == 3, "install: no attempt after the last");

    fresh(&installs_fail);
    const uint64_t gen = bc::generation();
    check(bc::begin(env(), kMod, &s) == KILN_ERR_UNAVAILABLE && bc::install_failed() && bc::generation() != gen,
          "install: Failed is final at once and the row's generation moves");

    fresh();
    check(bc::begin(env(), kMod, &s) == KILN_OK && bc::stats().installs == 1 && bc::usable(nullptr, &installed) &&
              installed,
          "install: the first begin installs, once");
    bc::end(kMod, s, KILN_BUILD_CURSOR_END_CLOSED);
    check(bc::begin(env(), kMod, &s) == KILN_OK && bc::stats().installs == 1, "install: a later begin installs nothing");
}

void writes() {
    fresh();
    Frame f;
    std::memset(f.b, 0xcc, sizeof f.b);
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);
    bc::apply(f.base(), kMem);
    check(f.valid() == 0xcc && bc::stats().applied == 0, "apply: a session without a target leaves the game's result");
    auto t = target(1024.5, 37.25, -2048.75, 0, 0.995f, 0);
    bc::set(env(), kMod, s, &t);
    bc::apply(f.base(), kMem);
    check(f.pos(0) == int64_t{2049} << 31 && f.pos(1) == int64_t{149} << 30 && f.pos(2) == -(int64_t{8195} << 30),
          "apply: the position goes to +0 as 32.32");
    check(f.normal(0) == 0 && f.normal(1) == 1.0f && f.normal(2) == 0, "apply: the normal, normalised, at +normal");
    check(f.material() == 0 && f.valid() == 1, "apply: material 0 and set 1");
    check(f.b[kResult + 0x25] == 0xcc && f.b[kResult + 0x29] == 0xcc && f.b[kResult - 1] == 0xcc,
          "apply: nothing else of the frame is written");
    check(status_of(kMod, s).applied == 1 && bc::stats().applied == 1, "apply: counted for the session and the process");
    bc::set(env(), kMod, s, nullptr);
    std::memset(f.b, 0xcc, sizeof f.b);
    bc::apply(f.base(), kMem);
    check(f.valid() == 0xcc, "apply: a cleared target leaves the game's result again");
    bc::set(env(), kMod, s, &t);
    bc::end(kMod, s, KILN_BUILD_CURSOR_END_CLOSED);
    bc::apply(f.base(), kMem);
    check(f.valid() == 0xcc, "apply: nothing after the session ended");

    // unbound: nothing (a build where the install never ran)
    bc::reset_for_tests();
    bc::session_live(kWorld);
    std::memset(f.b, 0xcc, sizeof f.b);
    bc::apply(f.base(), kMem);
    check(f.valid() == 0xcc, "apply: unbound does nothing");
}

void surface_materials() {
    fresh();
    Frame f;
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);
    auto t = target(12.25, 3, 4);
    bc::set(env(), kMod, s, &t);
    bc::apply(f.base(), kMem);
    f.b[kMaterialAt] = 41;
    bc::apply(f.base(), kMem);
    check(f.valid() == 1 && f.material() == 41, "soil: a valid hit right at the target keeps its material");
    f.b[kResult + 16] ^= 1;
    bc::apply(f.base(), kMem);
    check(f.material() == 0, "soil: a single fixed-point step in z is a different surface sample");
    f.b[kMaterialAt] = 42;
    f.b[kValidAt] = 0;
    bc::apply(f.base(), kMem);
    check(f.valid() == 1 && f.material() == 0, "soil: stale material behind a miss is ignored");
    f.b[kMaterialAt] = 42;
    f.b[kValidAt] = 2;
    bc::apply(f.base(), kMem);
    check(f.material() == 0, "soil: an invalid set byte cannot supply a material");
    const bc::Memory no_position{[](void* ctx, uintptr_t dst, const void* src, size_t n) {
        return src != ctx && fake_copy(nullptr, dst, src, n);
    }, f.b + kResult};
    f.b[kMaterialAt] = 42;
    bc::apply(f.base(), no_position);
    check(f.material() == 0 && f.valid() == 1, "soil: an unreadable hit cannot supply a material");
    f.b[kMaterialAt] = 42;
    t.position[0] += 1;
    bc::set(env(), kMod, s, &t);
    bc::apply(f.base(), kMem);
    check(f.material() == 0, "soil: a moved target cannot borrow the original hit's material");
    t.flags |= KILN_BUILD_CURSOR_TARGET_MATERIAL;
    t.reserved = 63;
    check(bc::set(env(), kMod, s, &t) == KILN_OK, "soil: the snapped row accepts its own material");
    bc::apply(f.base(), kMem);
    check(f.material() == 63 && f.valid() == 1 && f.pos(0) == int64_t{53} << 30, "soil: the snapped target writes its material with its position");
    t.reserved = 256;
    check(bc::set(env(), kMod, s, &t) == KILN_ERR_INVALID_ARGUMENT, "soil: an out-of-byte material is refused");
    t.reserved = 55;
    check(bc::set(env(0), kMod, s, &t) == KILN_BUILD_CURSOR_ERR_STALE, "soil: no live world refuses a material");
    check(bc::set(env(kWorld + 1), kMod, s, &t) == KILN_BUILD_CURSOR_ERR_STALE, "soil: a different world refuses a material");
    check(bc::set(env(), kOther, s, &t) == KILN_BUILD_CURSOR_ERR_STALE, "soil: a different owner cannot change the material");
    t.flags = KILN_BUILD_CURSOR_TARGET_MATERIAL;
    check(bc::set(env(), kMod, s, &t) == KILN_ERR_INVALID_ARGUMENT, "soil: material without a target is refused");
    f.b[kMaterialAt] = 44;
    bc::apply(f.base(), kMem);
    check(f.material() == 63, "soil: a rejected change leaves the whole previous target intact");
    t.flags = KILN_BUILD_CURSOR_TARGET_SET | KILN_BUILD_CURSOR_TARGET_MATERIAL;
    t.reserved = 0;
    check(bc::set(env(), kMod, s, &t) == KILN_OK, "soil: explicit zero is accepted");
    f.b[kMaterialAt] = 44;
    bc::apply(f.base(), kMem);
    check(f.material() == 0, "soil: explicit zero forces no material even on a real hit");
    t.reserved = 255;
    bc::set(env(), kMod, s, &t);
    bc::apply(f.base(), kMem);
    check(f.material() == 255, "soil: all eight bits reach the hovered voxel byte");
    t.flags = KILN_BUILD_CURSOR_TARGET_SET;
    t.reserved = 0;
    t.position[1] += 1;
    bc::set(env(), kMod, s, &t);
    bc::apply(f.base(), kMem);
    check(f.material() == 0, "soil: an air target cannot carry over a prior material");
    check(bc::set(env(0), kMod, s, nullptr) == KILN_OK, "soil: the owner may clear even during teardown");
    f.b[kMaterialAt] = 47;
    bc::apply(f.base(), kMem);
    check(f.material() == 47, "soil: clearing hands material back to the game");
    bc::set(env(), kMod, s, &t);
    const bc::Memory world_ends{[](void* ctx, uintptr_t dst, const void* src, size_t n) {
        if (src == ctx) bc::session_ended(kWorld);
        return fake_copy(nullptr, dst, src, n);
    }, f.b + kValidAt};
    f.b[kValidAt] = 0;
    bc::apply(f.base(), world_ends);
    check(f.valid() == 0 && f.material() == 47, "soil: losing the world during the hit read cancels the override");
}

void interrupted_soil_writes() {
    // A real hit already carries valid=1 and a material for its old position.
    auto t = target(12.25, 3, 4);
    t.flags |= KILN_BUILD_CURSOR_TARGET_MATERIAL;
    t.reserved = 63;
    for (const auto fail_at : {kResult, kResult + kNormal, kMaterialAt}) {
        fresh();
        Frame f;
        f.b[kMaterialAt] = 41;
        f.b[kValidAt] = 1;
        uint64_t s = 0;
        bc::begin(env(), kMod, &s);
        bc::set(env(), kMod, s, &t);
        const bc::Memory fault{[](void* ctx, uintptr_t dst, const void* src, size_t n) {
            return dst != reinterpret_cast<uintptr_t>(ctx) && fake_copy(nullptr, dst, src, n);
        }, f.b + fail_at};
        bc::apply(f.base(), fault);
        check(!f.valid() && bc::stats().applied == 0 && status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_FAULT,
              "soil: a fault cannot publish a partially replaced hit", std::to_string(fail_at));
    }
    for (const uint8_t fail_value : {0, 1}) {
        fresh();
        Frame f;
        f.b[kMaterialAt] = 41;
        f.b[kValidAt] = 1;
        uint64_t s = 0;
        bc::begin(env(), kMod, &s);
        bc::set(env(), kMod, s, &t);
        struct Fail { uint8_t* at; uint8_t value; } fail{f.b + kValidAt, fail_value};
        const bc::Memory fault{[](void* ctx, uintptr_t dst, const void* src, size_t n) {
            auto& fail = *static_cast<Fail*>(ctx);
            if (dst == reinterpret_cast<uintptr_t>(fail.at) && *static_cast<const uint8_t*>(src) == fail.value) return false;
            return fake_copy(nullptr, dst, src, n);
        }, &fail};
        bc::apply(f.base(), fault);
        check((fail_value ? !f.valid() : f.valid() && f.pos(0) == 0 && f.material() == 41) &&
                  bc::stats().applied == 0 && status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_FAULT,
              "soil: a fault on the valid byte preserves the original hit or leaves a miss", std::to_string(fail_value));
    }
    fresh();
    Frame f;
    f.b[kValidAt] = 1;
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);
    bc::set(env(), kMod, s, &t);
    const bc::Memory world_ends{[](void* ctx, uintptr_t dst, const void* src, size_t n) {
        if (dst == reinterpret_cast<uintptr_t>(ctx)) bc::session_ended(kWorld);
        return fake_copy(nullptr, dst, src, n);
    }, f.b + kMaterialAt};
    bc::apply(f.base(), world_ends);
    check(!f.valid() && bc::stats().applied == 0 && status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_WORLD,
          "soil: ending the world during a material write prevents publication");
}

// Farm Soil's level-6 cell material (Build_TerrainMaterial_T1_Farmsoil, managed/Kiln.TestKit/Fakes/WorldTables/TerrainPool.json).
constexpr uint8_t kFarmSoil = 39;

struct FakeVoxelWorld {
    uint32_t session = kWorld;
    bc::VoxelGridGeom geom{{0.0, 0.0, 0.0}, 0.5, {20480, 8192, 20480}};
    std::map<std::tuple<int32_t, int32_t, int32_t>, uint16_t> cells;
    bool loaded = true;
    bool geom_ok = true;
    std::atomic<uint64_t> reads{0};
    void (*on_read)(void*) = nullptr;
    void* on_read_ctx = nullptr;

    static uint16_t make(uint8_t material, uint8_t fill) {
        return static_cast<uint16_t>((static_cast<uint16_t>(fill) << 8) | material);
    }

    void set(int32_t x, int32_t y, int32_t z, uint8_t material, uint8_t fill) {
        cells[{x, y, z}] = make(material, fill);
    }

    bc::Voxels view() {
        return {
            [](void* ctx, uint32_t s, bc::VoxelGridGeom* out) -> bool {
                auto& w = *static_cast<FakeVoxelWorld*>(ctx);
                if (!w.geom_ok || s != w.session || !out) return false;
                *out = w.geom;
                return true;
            },
            [](void* ctx, uint32_t s, const int32_t origin[3], const uint32_t dims[3], uint16_t* out,
               size_t count) -> bool {
                auto& w = *static_cast<FakeVoxelWorld*>(ctx);
                w.reads.fetch_add(1, std::memory_order_relaxed);
                if (w.on_read) w.on_read(w.on_read_ctx);
                if (!w.loaded || s != w.session || !origin || !dims || !out) return false;
                const size_t n = static_cast<size_t>(dims[0]) * dims[1] * dims[2];
                if (n == 0 || n > count) return false;
                for (int a = 0; a < 3; ++a)
                    if (origin[a] < 0 || origin[a] + static_cast<int32_t>(dims[a]) > w.geom.cells_max[a]) return false;
                for (uint32_t z = 0; z < dims[2]; ++z)
                    for (uint32_t y = 0; y < dims[1]; ++y)
                        for (uint32_t x = 0; x < dims[0]; ++x) {
                            const auto it = w.cells.find({origin[0] + static_cast<int32_t>(x),
                                                          origin[1] + static_cast<int32_t>(y),
                                                          origin[2] + static_cast<int32_t>(z)});
                            out[(static_cast<size_t>(z) * dims[1] + y) * dims[0] + x] =
                                it == w.cells.end() ? 0 : it->second;
                        }
                return true;
            },
            this,
        };
    }
};

void terrain_material_sampling() {
    // Direct sampler checks over realistic 0.5 m level-6 voxel columns.
    FakeVoxelWorld world;
    const auto v = world.view();
    auto sample = [&](double x, double y, double z, float nx, float ny, float nz, uint8_t* out,
                      uint32_t session = kWorld) {
        int64_t fixed[3];
        float norm[3];
        auto t = target(x, y, z, nx, ny, nz);
        bc::target_ok(t, fixed, norm);
        return bc::sample_terrain_material(fixed, norm, session, v, out);
    };

    // Column (20, *, 24) -> world x=[10.0,10.5), z=[12.0,12.5):
    // y=100.0..100.5 (cy=200): Farm Soil (39), solid (255), over Stone (2) at cy=199, air with soil byte (0x0027) at cy=201
    world.set(20, 199, 24, 2, 255);
    world.set(20, 200, 24, kFarmSoil, 255);
    world.set(20, 201, 24, kFarmSoil, 0);

    uint8_t mat = 99;
    check(sample(10.25, 100.50, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: exact top face of Farm Soil reads Farm Soil despite fill-0 air cell above");
    check(sample(10.25, 100.49, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: 1 cm inside Farm Soil surface reads Farm Soil");
    check(sample(10.25, 100.65, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: slightly dipping bed (15 cm above soil) still reads Farm Soil");
    check(!sample(10.25, 101.00, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: prop top 0.5 m above Farm Soil reads 0 (does not leak soil beneath)");
    check(!sample(10.25, 103.00, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: air target far above terrain reads 0");

    // Partial surface cell: column (22, *, 24) -> x=[11.0,11.5):
    // cy=199 Stone (2, fill 255), cy=200 Farm Soil (fill 128), cy=201 air (0x0027)
    world.set(22, 199, 24, 2, 255);
    world.set(22, 200, 24, kFarmSoil, 128);
    world.set(22, 201, 24, kFarmSoil, 0);
    check(sample(11.25, 100.25, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: partial Farm Soil cell over Stone reads Farm Soil, not Stone");
    check(sample(11.25, 99.95, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: slightly rising Farm Soil bed (target 5 cm into Stone below top Farm Soil) reads top Farm Soil");
    // The probe reaches 0.375 m along -normal, measured from the top of the ground's cell (100.5 m here), not from the
    // visible surface inside it: the documented bound.
    check(sample(11.25, 100.85, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: a target 0.35 m above the partial cell's top still reads its Farm Soil");
    check(!sample(11.25, 100.90, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: a target 0.4 m above the ground's top cell reads 0");

    // Thin terrain sliver (fill <= 8) is ignored, matching the game's ground ray filter:
    // column (24, *, 24) -> x=[12.0,12.5): cy=200 grassland dirt (1, fill 8) over empty air
    world.set(24, 200, 24, 1, 8);
    check(!sample(12.25, 100.25, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: thin terrain sliver (fill <= 8) without solid terrain below reads 0");
    // Thin sliver over solid Farm Soil finds the solid Farm Soil underneath
    world.set(24, 199, 24, kFarmSoil, 255);
    check(sample(12.25, 100.10, 12.25, 0, 1, 0, &mat) && mat == kFarmSoil,
          "voxel: thin terrain sliver over Farm Soil steps through to Farm Soil");

    // Building block (material >= 128) over Farm Soil stops and returns 0 (not terrain):
    // column (26, *, 24) -> x=[13.0,13.5): cy=199 Farm Soil, cy=200 Wood block (143, fill 255), cy=201 room air (143, fill 0)
    world.set(26, 199, 24, kFarmSoil, 255);
    world.set(26, 200, 24, 143, 255);
    world.set(26, 201, 24, 143, 0);
    check(!sample(13.25, 100.50, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: building block floor over Farm Soil reads 0 (does not punch through to soil)");
    check(!sample(13.25, 100.65, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: target slightly above building block floor reads 0");
    check(!sample(13.25, 99.95, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: rising check hitting building block over Farm Soil reads 0");

    world.set(26, 201, 24, 143, 255);
    check(!sample(13.25, 99.95, 12.25, 0, 1, 0, &mat) && mat == 0,
          "voxel: a second block above the floor must not reveal the Farm Soil below it");

    // Non-vertical surface normal (vertical terrain bank): cx=29 is terrain material 5, cx=30 is air
    world.set(29, 200, 24, 5, 255);
    check(sample(15.00, 100.25, 12.25, 1, 0, 0, &mat) && mat == 5,
          "voxel: vertical terrain face probes along -normal and reads 5");

    // A diagonal can cross two cell faces between consecutive sample points. Starting in (33,201),
    // it enters (33,200) after 2.5 cm and (32,200) after 10 cm.
    world.set(32, 200, 24, kFarmSoil, 255);
    world.set(33, 200, 24, 143, 255);
    check(!sample(16.56, 100.52, 12.25, 0.6f, 0.8f, 0, &mat) && mat == 0,
          "voxel: an angled probe stops at the corner of a building block before soil");
    world.set(33, 200, 24, 2, 255);
    check(sample(16.56, 100.52, 12.25, 0.6f, 0.8f, 0, &mat) && mat == 2,
          "voxel: an angled probe reports the first terrain cell before soil");
    world.set(33, 200, 24, 143, 255);
    check(!sample(16.44, 100.38, 12.25, 0.6f, 0.8f, 0, &mat) && mat == 0,
          "voxel: the outward surface check cannot skip a building block corner");
    check(sample(16.5625, 100.5625, 12.25, 0.707107f, 0.707107f, 0, &mat) && mat == kFarmSoil,
          "voxel: crossing two faces together only touches the adjacent block");
    check(sample(15.97, 99.95, 11.93, -0.57735f, -0.57735f, -0.57735f, &mat) && mat == kFarmSoil,
          "voxel: a probe stepping across three positive faces reaches the fourth cell");

    // Unloaded tile, wrong session, out-of-bounds (including y < 0), unavailable geometry
    world.loaded = false;
    check(!sample(10.25, 100.50, 12.25, 0, 1, 0, &mat) && mat == 0, "voxel: unloaded tile reads 0");
    world.loaded = true;
    check(!sample(10.25, 100.50, 12.25, 0, 1, 0, &mat, kWorld + 1) && mat == 0, "voxel: wrong world session reads 0");
    check(!sample(10.25, -0.25, 12.25, 0, 1, 0, &mat) && mat == 0, "voxel: negative y (below grid) reads 0");
    world.geom_ok = false;
    check(!sample(10.25, 100.50, 12.25, 0, 1, 0, &mat) && mat == 0, "voxel: unavailable grid geometry reads 0");
    world.geom_ok = true;

    // End-to-end apply() hand-off to client_cursor's frame:
    fresh();
    Frame f;
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);

    // 1. Snapped SetTarget (no MATERIAL flag) on Farm Soil when game crosshair hit elsewhere (e.g. grassland dirt 1 at x=9.25)
    auto crosshair = target(9.25, 100.50, 12.25);
    bc::set(env(), kMod, s, &crosshair);
    bc::apply(f.base(), kMem);  // seeds frame with game-like hit at x=9.25
    f.b[kMaterialAt] = 1;       // crosshair hit grassland dirt
    f.b[kValidAt] = 1;

    auto snapped = target(10.25, 100.50, 12.25);  // SetTarget without explicit material, moved 1 m onto Farm Soil
    bc::set(env(), kMod, s, &snapped);
    world.reads.store(0);
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == kFarmSoil && f.pos(0) == int64_t{41} << 30 && world.reads.load() == 1,
          "voxel apply: moved SetTarget on Farm Soil writes Farm Soil and position into frame");

    // 2. Exact game hit keeps the game's own material without touching the voxel grid
    f.b[kMaterialAt] = 77;
    f.b[kValidAt] = 1;
    world.reads.store(0);
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == 77 && world.reads.load() == 0,
          "voxel apply: exact valid game hit preserves game material without voxel read");

    // 3. Explicit SetTargetWithMaterial (non-zero and explicit zero) wins over world terrain without reading voxels
    auto explicit_soil = target(10.25, 100.50, 12.25);
    explicit_soil.flags |= KILN_BUILD_CURSOR_TARGET_MATERIAL;
    explicit_soil.reserved = 41;
    bc::set(env(), kMod, s, &explicit_soil);
    f.b[kValidAt] = 0;
    world.reads.store(0);
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == 41 && world.reads.load() == 0,
          "voxel apply: SetTargetWithMaterial explicit byte overrides world terrain without voxel read");

    explicit_soil.reserved = 0;
    bc::set(env(), kMod, s, &explicit_soil);
    world.reads.store(0);
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == 0 && world.reads.load() == 0,
          "voxel apply: SetTargetWithMaterial explicit 0 forces 0 even on Farm Soil");

    // 4. Moved SetTarget on building block, air/prop, unloaded tile, or nullptr voxels writes 0
    auto on_block = target(13.25, 100.50, 12.25);
    bc::set(env(), kMod, s, &on_block);
    f.b[kMaterialAt] = kFarmSoil;
    f.b[kValidAt] = 0;
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == 0, "voxel apply: SetTarget on building block writes 0");

    auto in_air = target(10.25, 101.00, 12.25);
    bc::set(env(), kMod, s, &in_air);
    f.b[kMaterialAt] = kFarmSoil;
    f.b[kValidAt] = 0;
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == 0, "voxel apply: SetTarget on prop/air writes 0");

    bc::set(env(), kMod, s, &snapped);
    world.loaded = false;
    f.b[kMaterialAt] = kFarmSoil;
    f.b[kValidAt] = 0;
    bc::apply(f.base(), kMem, &v);
    check(f.valid() == 1 && f.material() == 0, "voxel apply: unloaded tile falls back to 0");
    world.loaded = true;

    f.b[kMaterialAt] = kFarmSoil;
    f.b[kValidAt] = 0;
    bc::apply(f.base(), kMem, nullptr);
    check(f.valid() == 1 && f.material() == 0, "voxel apply: no voxel source falls back to 0");

    // 5. Ending the world during voxel read cancels publication
    world.on_read = [](void*) { bc::session_ended(kWorld); };
    f.b[kValidAt] = 0;
    f.b[kMaterialAt] = 19;
    bc::apply(f.base(), kMem, &v);
    world.on_read = nullptr;
    check(f.valid() == 0 && f.material() == 19,
          "voxel apply: losing the world during voxel sampling cancels the override");
}

void ends() {
    fresh();
    uint64_t s = 0;
    auto t = target(1, 2, 3);
    bc::begin(env(), kMod, &s);
    bc::end(kMod, s, KILN_BUILD_CURSOR_END_GAME_MENU);
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_GAME_MENU, "end: the mod's layer's GAME_MENU");
    bc::begin(env(), kMod, &s);
    bc::end(kMod, s, KILN_BUILD_CURSOR_END_DEATH);
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_DEATH, "end: DEATH");
    bc::begin(env(), kMod, &s);
    bc::end(kMod, s, KILN_BUILD_CURSOR_END_WORLD);
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_CLOSED, "end: a mod cannot claim WORLD (CLOSED)");

    bc::begin(env(), kMod, &s);
    bc::set(env(), kMod, s, &t);
    bc::session_ended(kWorld);
    Frame f;
    bc::apply(f.base(), kMem);
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_WORLD && f.valid() == 0,
          "end: the client world's STOPPING ends it (WORLD); nothing applied");
    bc::session_live(kWorld + 1);
    check(bc::begin(env(kWorld + 1), kMod, &s) == KILN_OK, "end: a new world begins anew");
    bc::session_live(kWorld + 2);
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_WORLD,
          "end: another live world ends it even without its STOPPING");

    bc::begin(env(kWorld + 2), kMod, &s);
    bc::owner_gone(kOther);
    check(status_of(kMod, s).state == KILN_BUILD_CURSOR_STATE_ACTIVE, "end: another owner's revocation leaves it");
    bc::owner_gone(kMod);
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_UNLOADED, "end: its owner's revocation (UNLOADED)");

    // a session of the live world is only applied while that world is live
    bc::begin(env(kWorld + 2), kMod, &s);
    bc::set(env(kWorld + 2), kMod, s, &t);
    Frame g;
    bc::session_live(0);
    bc::apply(g.base(), kMem);
    check(g.valid() == 0, "apply: not while no client world is live (a loading screen)");

    // a faulting write ends the session FAULT
    bc::session_live(kWorld + 2);
    bc::end(kMod, s, KILN_BUILD_CURSOR_END_CLOSED);
    bc::begin(env(kWorld + 2), kMod, &s);
    bc::set(env(kWorld + 2), kMod, s, &t);
    g_fault.store(true);
    bc::apply(g.base(), kMem);
    g_fault.store(false);
    bc::apply(g.base(), kMem);
    check(g.valid() == 0 && bc::stats().faults == 1, "apply: a faulting write stops the writes of that session");
    check(status_of(kMod, s).end_reason == KILN_BUILD_CURSOR_END_FAULT, "end: the fault ends it (FAULT) at the next call");
    check(bc::begin(env(kWorld + 2), kMod, &s) == KILN_OK, "end: a faulted session frees the client for a new one");
    bc::set(env(kWorld + 2), kMod, s, &t);
    bc::apply(g.base(), kMem);
    check(g.valid() == 1, "apply: the new session writes again");
}

void held_write() {
    fresh();
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);
    auto t = target(5, 6, 7);
    bc::hold_write_for_tests(true);
    bc::set(env(), kMod, s, &t);
    Frame f;
    bc::apply(f.base(), kMem);
    check(f.valid() == 0 && bc::stats().skipped == 1, "apply: a target write in progress skips the visit (counted)");
    bc::hold_write_for_tests(false);
    bc::apply(f.base(), kMem);
    check(f.valid() == 1 && f.pos(0) == int64_t{5} << 32, "apply: the write done, the next visit applies it");
}

void producer_allocates_nothing() {
    fresh();
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);
    auto t = target(10.25, 100.50, 12.25);
    bc::set(env(), kMod, s, &t);
    FakeVoxelWorld world;
    world.set(20, 200, 24, kFarmSoil, 255);
    const auto v = world.view();
    Frame f;
    t_allocs = 0;
    t_counting = true;
    for (int i = 0; i < 100; ++i) {
        f.b[kValidAt] = 0;
        bc::apply(f.base(), kMem, &v);
    }
    t_counting = false;
    check(t_allocs == 0 && f.material() == kFarmSoil, "apply: allocates nothing (including voxel terrain sampling)",
          std::to_string(t_allocs) + " allocations");
}

void no_torn_targets() {
    fresh();
    uint64_t s = 0;
    bc::begin(env(), kMod, &s);
    FakeVoxelWorld world;
    // Flat Farm Soil (39) at y = 100.5 for every positive x, z cell in the positive-target range.
    const bc::Voxels flat_soil{
        [](void*, uint32_t sess, bc::VoxelGridGeom* out) -> bool {
            if (sess != kWorld || !out) return false;
            *out = {{0.0, 0.0, 0.0}, 0.5, {100000, 8192, 100000}};
            return true;
        },
        [](void*, uint32_t sess, const int32_t origin[3], const uint32_t dims[3], uint16_t* out, size_t count) -> bool {
            if (sess != kWorld || !origin || !dims || !out) return false;
            const size_t n = static_cast<size_t>(dims[0]) * dims[1] * dims[2];
            if (n == 0 || n > count) return false;
            for (uint32_t z = 0; z < dims[2]; ++z)
                for (uint32_t y = 0; y < dims[1]; ++y)
                    for (uint32_t x = 0; x < dims[0]; ++x) {
                        const int32_t cy = origin[1] + static_cast<int32_t>(y);
                        out[(static_cast<size_t>(z) * dims[1] + y) * dims[0] + x] =
                            cy == 200 ? FakeVoxelWorld::make(kFarmSoil, 255) : 0;
                    }
            return true;
        },
        nullptr,
    };
    std::atomic<bool> stop{false};
    std::atomic<int> torn{0};
    std::thread producer([&] {
        Frame f;
        while (!stop.load(std::memory_order_relaxed)) {
            std::memset(f.b, 0, sizeof f.b);
            bc::apply(f.base(), kMem, &flat_soil);
            if (!f.valid()) continue;
            // Odd targets are implicit SetTarget on y=100.5 Farm Soil (material 39, normal +Y);
            // even targets are explicit SetTargetWithMaterial at y=-i (material 41, normal +X).
            if (f.pos(0) > 0) {
                if (f.pos(0) != f.pos(2) || f.pos(1) != (int64_t{201} << 31) || f.normal(1) != 1.0f ||
                    f.material() != kFarmSoil)
                    torn.fetch_add(1);
            } else {
                if (f.pos(0) != f.pos(1) || f.pos(1) != f.pos(2) || f.normal(0) != 1.0f || f.material() != 41)
                    torn.fetch_add(1);
            }
        }
    });
    for (int i = 1; i <= 20000; ++i) {
        KilnBuildCursorTarget t{};
        if (i & 1) {
            t = target(i, 100.5, i, 0, 1, 0);
        } else {
            t = target(-i, -i, -i, 1, 0, 0);
            t.flags |= KILN_BUILD_CURSOR_TARGET_MATERIAL;
            t.reserved = 41;
        }
        bc::set(env(), kMod, s, &t);
        if (i % 1000 == 0) bc::set(env(), kMod, s, nullptr);
    }
    stop.store(true);
    producer.join();
    check(torn.load() == 0, "apply: a reader on another thread never applies a torn target",
          std::to_string(torn.load()) + " torn");
}

}  // namespace

int main() {
    __sanitizer_install_malloc_and_free_hooks(&on_malloc, &on_free);
    layouts();
    targets();
    refusals();
    lazy_install();
    writes();
    surface_materials();
    interrupted_soil_writes();
    terrain_material_sampling();
    ends();
    held_write();
    producer_allocates_nothing();
    no_torn_targets();
    std::printf("%d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
