// SPDX-License-Identifier: MIT
// gate: binder net (kiln.net raises the size of the game's store for received messages: one field of the session's config, in
// its caller's frame, for the length of the call that makes the session; it reads the parent heap's fill through
// kiln.hooks' safe read; docs/re/network.md "The store for received messages")
// gate: raw-function function hook on net/SessionCreate (the session's create, called once by the app); the only game code it
// calls is that function's own continuation
#include "receive_store_hook.h"

#include <atomic>
#include <cstddef>
#include <cstring>
#include <string>

#include "kiln_hook.hpp"
#include "receive_store.h"

namespace knet::rstore {
namespace {

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

// Set by install(), before the game's first instruction; then only read.
const KilnHooksApi* g_hooks = nullptr;
Log g_log = nullptr;
kiln::RawHook g_hook;
struct Layout {
    int64_t receive = -1, send = -1, meta = -1;                   // in the session's config
    int64_t heap = -1, used = -1, capacity = -1, name = -1, len = -1;  // the parent heap: its inner heap, and its numbers
} g_at;
std::atomic<uint64_t> g_size{0};

template <class T>
bool read(uintptr_t at, T* out) {
    return g_hooks->read(at, out, sizeof *out) == KILN_OK;
}

// The parent heap's fill: only of the heap that names itself Game_ClientPermanent, so a layout that moved reads as unknown.
Heap read_heap(uintptr_t self) {
    Heap h;
    if (g_at.used < 0 || !self) return h;
    const uintptr_t inner = self + static_cast<uintptr_t>(g_at.heap);
    uintptr_t name = 0;
    uint64_t len = 0, used = 0, capacity = 0;
    char text[sizeof kParentHeap - 1] = {};
    if (!read(inner + static_cast<uintptr_t>(g_at.name), &name) || !read(inner + static_cast<uintptr_t>(g_at.len), &len) || !name ||
        len != sizeof text || g_hooks->read(name, text, sizeof text) != KILN_OK || std::memcmp(text, kParentHeap, sizeof text) ||
        !read(self + static_cast<uintptr_t>(g_at.used), &used) || !read(inner + static_cast<uintptr_t>(g_at.capacity), &capacity) ||
        capacity < kMiB || capacity > (uint64_t{1} << 40) || used > capacity)
        return h;
    h.known = true;
    h.used = used;
    h.capacity = capacity;
    return h;
}

// (result, parent heap, config) -> result: the config is a local of the app's creation step, which the session's init reads
// inside this call (docs/re/network.md). The receive size is changed there for the call and put back before anything else.
void* make_session(void* result, void* parent, void* config) {
    const uintptr_t at = reinterpret_cast<uintptr_t>(config);
    Sizes s;
    if (!config || !read(at + static_cast<uintptr_t>(g_at.receive), &s.receive)) {
        g_log(KILN_LOG_WARN, "net: the game's session settings do not read as expected: its store for messages stays its own");
        return g_hook.call<void*>(result, parent, config);
    }
    if (g_at.send < 0 || !read(at + static_cast<uintptr_t>(g_at.send), &s.send)) s.send = 0;
    if (g_at.meta < 0 || !read(at + static_cast<uintptr_t>(g_at.meta), &s.meta)) s.meta = 0;
    Plan p;
    std::string line;
    try {
        p = plan(s, read_heap(reinterpret_cast<uintptr_t>(parent)));
        line = made_line(p);
    } catch (...) {  // out of memory: the game's own session
        return g_hook.call<void*>(result, parent, config);
    }
    char* field = static_cast<char*>(config) + g_at.receive;
    const bool grow = p.choice == Choice::grow;
    if (grow) std::memcpy(field, &p.size, sizeof p.size);
    void* made = g_hook.call<void*>(result, parent, config);
    if (grow) std::memcpy(field, &p.have, sizeof p.have);
    g_size.store(p.size, std::memory_order_relaxed);
    g_log(KILN_LOG_INFO, line.c_str());  // the game's own size is no fault: nothing a player could do about it
    return made;
}

}  // namespace

void install(const KilnApi* api, KilnOwner owner, bool wanted, Log log) {
    g_log = log;
    if (!wanted) {
        log(KILN_LOG_INFO, "net: the game's store for messages from the server stays its own (config/network.json \"receiveStore\": "
                           "false, or KILN_NET_RECEIVE_STORE=0)");
        return;
    }
    const auto cst = [api](const char* name, int64_t* out) { return api->constant(ks(name), out) == KILN_OK; };
    g_hooks = kiln::hooks_v2(api);
    uintptr_t create = 0;
    if (!g_hooks || !api->feature(ks("net.receive_store")) || api->symbol(ks("net/SessionCreate"), &create) != KILN_OK || !create ||
        !cst("net/session_config.receive", &g_at.receive)) {
        log(KILN_LOG_INFO, "net: the game's store for messages from the server stays its own on this game build (sigdb net.receive_store)");
        return;
    }
    // Without these the heap's fill is not known and the store is raised all the same (receive_store.h).
    if (!api->feature(ks("net.receive_store_room")) || !cst("net/session_config.send", &g_at.send) ||
        !cst("net/session_config.meta", &g_at.meta) || !cst("build/tlsf.heap", &g_at.heap) || !cst("build/tlsf.stats_used", &g_at.used) ||
        !cst("build/heap.capacity", &g_at.capacity) || !cst("build/heap.name_ptr", &g_at.name) || !cst("build/heap.name_len", &g_at.len))
        g_at.send = g_at.meta = g_at.heap = g_at.used = g_at.capacity = g_at.name = g_at.len = -1;
    if (!g_hook.install(api, owner, create, reinterpret_cast<void*>(&make_session), "net/SessionCreate"))
        log(KILN_LOG_WARN, (std::string("net: the game's store for messages from the server stays its own: ") + g_hook.error()).c_str());
}

uint64_t store_size() noexcept { return g_size.load(std::memory_order_relaxed); }

}  // namespace knet::rstore
