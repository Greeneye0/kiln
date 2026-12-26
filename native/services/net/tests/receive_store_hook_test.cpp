// SPDX-License-Identifier: MIT
// What Kiln does around the call that makes the game's session (receive_store_hook.cpp), against a made-up session create,
// config and parent heap: the store is made 8 MiB only from the game's 1 MiB, the config comes back as the caller had it, a
// full heap or another size leaves it, and nothing is hooked when switched off or unplaced. The hook goes through the real
// kiln_hook.hpp and a made-up kiln.hooks. No game. install() runs once per process: every case is a process of its own.
#include <sys/wait.h>
#include <unistd.h>

#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../receive_store.h"
#include "../receive_store_hook.h"
#include "kiln_hook.hpp"

namespace rs = knet::rstore;

namespace {

constexpr uint64_t M = rs::kMiB;
int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    g_failed += !ok;
}

std::vector<std::pair<int, std::string>> g_said;
void say(int level, const char* text) { g_said.emplace_back(level, text); }
bool said(int level, const char* part) {
    for (const auto& [l, t] : g_said)
        if (l == level && t.find(part) != std::string::npos) return true;
    return false;
}

// ---- the game: the session's config (a local of its caller) and the parent heap, as the sigdb offsets place them ----
struct Config {
    uint8_t before[0x18];
    uint64_t send = 8 * M, receive = M, meta = 16 * M;
    uint8_t after[16];
};
struct ParentHeap {
    uint8_t bytes[0x100] = {};
    char name[32] = "Game_ClientPermanent";
    void fill(uint64_t used, uint64_t capacity, const char* text = "Game_ClientPermanent") {
        std::strncpy(name, text, sizeof name - 1);
        const uintptr_t p = reinterpret_cast<uintptr_t>(name);
        const uint64_t len = std::strlen(name);
        std::memcpy(bytes + 8 + 8, &p, 8);          // inner.name_ptr
        std::memcpy(bytes + 8 + 0x10, &len, 8);     // inner.name_len
        std::memcpy(bytes + 0xa0, &used, 8);        // stats_used
        std::memcpy(bytes + 8 + 0xe8, &capacity, 8);  // inner.capacity
    }
};
struct Made {
    void* result;
    void* parent;
    uint64_t send, receive, meta;
};
std::vector<Made> g_made;
int g_result = 0;
void* create(void* result, void* parent, void* config) {
    const auto* c = static_cast<const Config*>(config);
    g_made.push_back({result, parent, c->send, c->receive, c->meta});
    return result;
}

// ---- kiln.hooks and Kiln's table ----
void* g_handler = nullptr;
int g_installs = 0;
bool g_no_feature = false, g_no_room_feature = false, g_refuse = false;
std::string str(KilnStr s) { return {s.ptr, s.len}; }
KilnResult KILN_CALL h_read(uintptr_t a, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return KILN_OK;
}
KilnResult KILN_CALL h_raw_detour(KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) {
    check(target == reinterpret_cast<uintptr_t>(&create), "only the session's create is hooked");
    if (g_refuse) return KILN_ERR_UNAVAILABLE;
    ++g_installs;
    g_handler = fn;
    *original = reinterpret_cast<void*>(target), *out = 7;
    return KILN_OK;
}
KilnResult KILN_CALL h_revoke(KilnHandle) { return g_handler = nullptr, KILN_OK; }
uintptr_t KILN_CALL h_caller(KilnHandle) { return 0; }
KilnHooksApi g_hooks{};
const void* KILN_CALL k_service(KilnStr name, uint32_t) { return str(name) == KILN_HOOKS_SERVICE ? &g_hooks : nullptr; }
bool KILN_CALL k_feature(KilnStr name) {
    return str(name) == "net.receive_store" ? !g_no_feature : str(name) == "net.receive_store_room" && !g_no_room_feature;
}
KilnResult KILN_CALL k_symbol(KilnStr name, uintptr_t* out) {
    if (str(name) != "net/SessionCreate") return KILN_ERR_NOT_FOUND;
    *out = reinterpret_cast<uintptr_t>(&create);
    return KILN_OK;
}
KilnResult KILN_CALL k_constant(KilnStr name, int64_t* out) {
    static const std::map<std::string, int64_t> constants = {{"net/session_config.receive", 0x20}, {"net/session_config.send", 0x18},
        {"net/session_config.meta", 0x28}, {"build/tlsf.heap", 8}, {"build/tlsf.stats_used", 0xa0}, {"build/heap.capacity", 0xe8},
        {"build/heap.name_ptr", 8}, {"build/heap.name_len", 0x10}};
    const auto it = constants.find(str(name));
    return it == constants.end() ? KILN_ERR_NOT_FOUND : (*out = it->second, KILN_OK);
}
KilnApi g_api{};

void start(bool wanted = true) {
    g_hooks.header = {sizeof(KilnHooksApi), KILN_HOOKS_VERSION};
    g_hooks.read = &h_read, g_hooks.raw_detour = &h_raw_detour, g_hooks.revoke = &h_revoke, g_hooks.caller = &h_caller;
    g_api.size = sizeof g_api;
    g_api.service = &k_service, g_api.feature = &k_feature, g_api.symbol = &k_symbol, g_api.constant = &k_constant;
    rs::install(&g_api, 1, wanted, &say);
}

// The app's creation step makes the session: through Kiln's handler where hooked. The config must be the caller's own after.
void session(ParentHeap& heap, uint64_t receive = M) {
    Config config;
    std::memset(config.before, 0xa5, sizeof config.before);
    std::memset(config.after, 0x5a, sizeof config.after);
    config.receive = receive;
    const Config was = config;
    auto* fn = g_handler ? reinterpret_cast<decltype(&create)>(g_handler) : &create;
    void* made = fn(&g_result, &heap, &config);
    check(made == &g_result && std::memcmp(&config, &was, sizeof config) == 0, "the create's result and the caller's config come back as they were");
}
uint64_t made_with() { return g_made.empty() ? 0 : g_made.back().receive; }

void raised() {
    start();
    ParentHeap heap;
    heap.fill(172 * M, 210 * M);  // what a running game has in it by then (docs/re/network.md)
    session(heap);
    check(g_made.size() == 1 && made_with() == 8 * M && g_made[0].send == 8 * M && g_made[0].meta == 16 * M && g_made[0].parent == &heap,
          "the game's 1 MiB is made 8 MiB; the other sizes and the parent heap as they were");
    check(rs::store_size() == 8 * M && said(KILN_LOG_INFO, "1 MiB raised to 8 MiB") && said(KILN_LOG_INFO, "had 172 of 210 MiB in use"),
          "one line with the heap's fill");
}
void another() {
    start();
    ParentHeap heap;
    heap.fill(172 * M, 210 * M);  // what a running game has in it by then (docs/re/network.md)
    session(heap, 16 * M);
    check(made_with() == 16 * M && rs::store_size() == 16 * M && said(KILN_LOG_INFO, "not the game's own 1 MiB"), "a larger size stays");
}
void full() {
    start();
    ParentHeap heap;
    heap.fill(180 * M, 210 * M);
    session(heap);
    check(made_with() == M && rs::store_size() == M && said(KILN_LOG_INFO, "stays 1 MiB"), "a full heap: the game's own size, said");
}
void other_heap() {
    start();
    ParentHeap heap;
    heap.fill(180 * M, 210 * M, "Game_Ui");
    session(heap);
    check(made_with() == 8 * M && said(KILN_LOG_INFO, "could not be read"), "a heap that does not name itself Game_ClientPermanent is not read");
}
void no_numbers() {
    g_no_room_feature = true;
    start();
    ParentHeap heap;
    heap.fill(180 * M, 210 * M);
    session(heap);
    check(made_with() == 8 * M && said(KILN_LOG_INFO, "could not be read"), "without the heap's numbers it is raised all the same");
}
void off() {
    start(false);
    check(g_installs == 0 && said(KILN_LOG_INFO, "stays its own"), "switched off: nothing hooked, said");
}
void unplaced() {
    g_no_feature = true;
    start();
    check(g_installs == 0 && said(KILN_LOG_INFO, "on this game build"), "a build without the places: nothing hooked, said");
}
void refused() {
    g_refuse = true;
    start();
    check(g_installs == 0 && said(KILN_LOG_WARN, "stays its own"), "a hook that does not install is said");
}

}  // namespace

int main() {
    int bad = 0;
    for (auto fn : {&raised, &another, &full, &other_heap, &no_numbers, &off, &unplaced, &refused}) {
        std::fflush(stdout);
        const pid_t pid = fork();
        if (pid == 0) {
            fn();
            std::fflush(stdout);
            _exit(g_failed ? 1 : 0);
        }
        int status = 1;
        waitpid(pid, &status, 0);
        bad += !WIFEXITED(status) || WEXITSTATUS(status) != 0;
    }
    std::printf(bad ? "receive_store_hook_test: %d case(s) FAILED\n" : "receive_store_hook_test: all passed\n", bad);
    return bad != 0;
}
