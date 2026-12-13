// SPDX-License-Identifier: MIT
// Destroy between RegisterAllPrograms and SimStep, including after a prior hosted session.
#include "../src/tick_drain.h"
#include "../src/tick_watch.h"

#include <algorithm>
#include <atomic>
#include <cassert>
#include <memory>
#include <vector>

namespace kiln::tick {
constexpr uint32_t server = KILN_WORLD_SERVER;
constexpr int64_t g_off_kind = 0, g_world_storage = 0;
std::atomic<bool> g_faulted{false};
std::atomic<uint32_t> g_sessions[KILN_WORLD_KINDS]{}, g_generation{};
std::atomic<uint64_t> g_steps[KILN_WORLD_KINDS]{};
const char* kKindName[] = {"server", "prediction", "client"};
WaitWatch g_wait_watch;
uint8_t kind = server;
int waits, destroyed, stopped, clock_edges;
#include "world_owner.inc"
uintptr_t worlds[KILN_WORLD_KINDS]{};
namespace worldinfo {
uintptr_t world(uint32_t k) { return worlds[k]; }
void set_world(uint32_t k, uintptr_t w) { worlds[k] = w; }
}
namespace guard {
bool copy(uint8_t* out, uintptr_t, size_t) { *out = kind; return true; }
bool task(KilnTaskFn fn, void* p, unsigned long*) { fn(p); return true; }
}
namespace reg {
bool owner_alive(KilnOwner o) { return o != 9; }
std::string owner_name(KilnOwner) { return {}; }
}
namespace tasks_svc { void session_stopping(uint32_t, uint32_t) { ++stopped; } }
namespace window_clock {
void stopping() { ++clock_edges; }
void stopped() { ++clock_edges; }
}
struct Hook { template<class T> void call(uintptr_t) { ++destroyed; } } g_destroy_hook;
void (*g_wait_jobs)(uintptr_t) = [](uintptr_t) { ++waits; };
double now_ms() { return 0; }
void disable(const char*) { assert(false); }
void remove(KilnHandle) { assert(false); }
void log(const char*, ...) {}
#define __fastcall
#define KLOG_I log
#define KLOG_W log
#define KLOG_E log
#include "tick_destroy.inc"

void subscribe(KilnOwner owner, std::vector<KilnWorldEvent>& events) {
    auto s = std::make_shared<Sub>();
    s->owner = owner;
    s->user = &events;
    s->event = [](const KilnWorldEvent* e, void* user) {
        assert(waits == destroyed + 1 && e->event == KILN_WORLD_STOPPING);
        static_cast<std::vector<KilnWorldEvent>*>(user)->push_back(*e);
    };
    g_subs.push_back(s);
}
} // namespace kiln::tick

int main() {
    using namespace kiln::tick;
    std::vector<KilnWorldEvent> service, other;
    g_service_owners = {7, 8};
    g_published = {{8, "kiln.other", nullptr}, {7, "kiln.world", nullptr}};
    subscribe(7, service);
    subscribe(8, other);
    hk_world_destroy(100);
    assert(service.size() == 1 && service.back().world == 100 && service.back().session == 0);
    assert(other.empty() && !stopped && !clock_edges && !g_generation && !g_sessions[server]);
    // A registered world can be followed by a real session at the same address.
    worlds[server] = 100;
    g_sessions[server] = 1;
    hk_world_destroy(100);
    assert(service.size() == 2 && other.size() == 1 && other.back().session == 1);
    assert(stopped == 1 && clock_edges == 2 && g_generation == 1 && !worlds[server]);
    hk_world_destroy(200);
    assert(service.size() == 3 && service.back().world == 200 && service.back().session == 0);
    assert(waits == 3 && destroyed == 3 && other.size() == 1 && g_generation == 1 && g_sessions[server] == 1);
    // Never stop a different running server. A missing publisher must never mean broadcast.
    worlds[server] = 300;
    hk_world_destroy(200);
    assert(worlds[server] == 300);
    worlds[server] = 0;
    g_service_owners.clear();
    hk_world_destroy(200);
    kind = KILN_WORLD_CLIENT;
    g_service_owners = {7};
    hk_world_destroy(200);
    assert(service.size() == 3 && other.size() == 1 && destroyed == 6 && stopped == 1 && clock_edges == 2);
}
