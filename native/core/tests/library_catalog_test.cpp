// SPDX-License-Identifier: MIT
#include "library_catalog_fixture.h"
#include <cassert>
#include <cstdio>
#include <thread>
#ifdef KILN_CATALOG_LOCKS
#include <mutex>
#include <pthread.h>

thread_local uint64_t locks{};
extern "C" int __real_pthread_mutex_lock(pthread_mutex_t*);
extern "C" int __wrap_pthread_mutex_lock(pthread_mutex_t* m) {
    ++locks;
    return __real_pthread_mutex_lock(m);
}
#endif

using namespace library_catalog_fixture;

namespace {
struct Listener {
    unsigned calls{}, faults{}, releases{};
    int64_t value{};
    bool succeeds = true;
    static int KILN_CALL receive(void* p, int64_t timestamp) {
        auto& row = *static_cast<Listener*>(p);
        ++row.calls;
        row.value = timestamp;
        return row.succeeds ? 1 : 0;
    }
    static void KILN_CALL disabled(void* p) { ++static_cast<Listener*>(p)->faults; }
    static void KILN_CALL dropped(void* p) { ++static_cast<Listener*>(p)->releases; }
    KilnHandle add(const Table& t, KilnOwner owner, int priority = 0) {
        return t.stage(t.context, owner, priority, this, receive, disabled, dropped);
    }
};

void requirements() {
    Host client(KILN_SIDE_CLIENT);
    Listener l;
    assert(!l.add(client.bridge.table, 1) && !client.installs);
    Host host(KILN_SIDE_SERVER, false);
    auto& t = host.bridge.table;
    assert(!l.add(t, 1));
    host.resolved = true;
    host.enabled = false;
    assert(!l.add(t, 1));
    host.enabled = true;
    assert(!l.add(t, 0) && !l.add(t, 999));
    host.alive = false;
    assert(!l.add(t, 1));
    host.alive = true;
    host.accept = false;
    assert(!l.add(t, 1) && !host.installs && !l.releases);
    host.accept = true;
    KilnGameFuncSubDesc legacy{};
    legacy.size = sizeof(legacy);
    legacy.func_id = weather;
    legacy.phase = KILN_GF_PHASE_OBSERVE;
    KilnHandle h{};
    unsigned legacy_calls = 0;
    auto before = [](KilnGameFuncCall*, void* ctx) { ++*static_cast<unsigned*>(ctx); };
    assert(host.core.subscribe(1, &legacy, before, &legacy_calls, &h) == KILN_OK);
    assert(!host.checked && !l.add(t, 1) && !t.ready(t.context, 1, h));
    t.close(t.context, 1, h);
    host.dispatch(1);
    assert(legacy_calls == 1 && !l.calls && !l.releases && host.installs == 1);
    assert(host.core.unsubscribe(h) == KILN_OK);
}

void sharing() {
    Host host;
    auto& t = host.bridge.table;
    Listener first, sibling, peer;
    const auto one = first.add(t, 1, 20), two = sibling.add(t, 1, 10), three = peer.add(t, 2);
    assert(one && two && three && host.checked && host.installs == 1 && !host.originals);
    assert(t.ready(t.context, 1, one) && t.ready(t.context, 2, three));
    assert(!t.ready(t.context, 1, three));
    t.close(t.context, 1, three);
    assert(t.ready(t.context, 2, three));
    constexpr int64_t sample = -9876543210987ll;
    host.dispatch(sample);
    assert(first.value == sample && sibling.value == sample && peer.value == sample && host.originals == 1);
    KilnCallFrame fake{};
    assert(host.core.invoke_hook_for_test(weather, &fake, 0) == KILN_OK);
    server_tick = false;
    host.dispatch(1);
    server_tick = true;
    host.success = false;
    host.dispatch(2);
    host.success = true;
    host.enabled = false;
    assert(!t.ready(t.context, 1, one));
    host.dispatch(3);
    host.enabled = true;
    host.alive = false;
    assert(!t.ready(t.context, 2, three));
    host.dispatch(4);
    host.alive = true;
    assert(first.calls == 1 && peer.calls == 1 && sibling.calls == 1 && host.originals == 5);
    first.succeeds = false;
    host.dispatch(5);
    assert(first.calls == 2 && sibling.calls == 1 && peer.calls == 2);
    assert(!t.ready(t.context, 1, one) && !t.ready(t.context, 1, two) && t.ready(t.context, 2, three));
    assert(first.faults == 1 && sibling.faults == 1 && !peer.faults && host.faults == 1);
    host.dispatch(6);
    assert(peer.value == 6 && peer.calls == 3 && host.originals == 7);
    host.enabled = false;
    t.close(t.context, 2, three);
    host.enabled = true;
    assert(!t.ready(t.context, 2, three));
    assert(first.releases == 1 && sibling.releases == 1 && peer.releases == 1);
    for (int i = 0; i < 256; ++i) {
        auto h = peer.add(t, 2);
        assert(h && h != three && t.ready(t.context, 2, h));
        t.close(t.context, 2, three);
        assert(t.ready(t.context, 2, h));
        t.close(t.context, 2, h);
    }
    assert(host.installs == 1 && peer.releases == 257);
}

void concurrent_close() {
    Host host;
    auto& t = host.bridge.table;
    Listener peer;
    const auto ticket = peer.add(t, 1);
    assert(ticket != 0);
    std::atomic<bool> entered{false};
    std::thread reader([&] {
        host.dispatch(42);
        entered.store(true);
        for (int i = 0; i < 5000; ++i) host.dispatch(i);
    });
    while (!entered.load()) std::this_thread::yield();
    t.close(t.context, 1, ticket);
    reader.join();
    const auto count = peer.calls;
    assert(count && !t.ready(t.context, 1, ticket));
    host.dispatch(-1);
    assert(peer.calls == count && peer.releases == 1 && !peer.faults && host.originals == 5002);
}

#ifdef KILN_CATALOG_LOCKS
void no_writer_lock() {
    Host host;
    auto& table = host.bridge.table;
    Listener listeners[32];
    KilnHandle handles[32];
    for (unsigned i = 0; i < 32; ++i) {
        handles[i] = listeners[i].add(table, i + 1, i % 7);
        assert(handles[i]);
    }
    host.dispatch(42);
    // Confirm the linker interposition before measuring. No other thread
    // participates in this dedicated server observation workload.
    std::mutex check;
    locks = 0;
    { std::lock_guard lock(check); }
    assert(locks > 0);
    locks = 0;
    for (int i = 0; i < 4096; ++i) host.dispatch(i);
    auto total = locks;
    std::fprintf(stderr, "catalog: 4096 completed entries with 32 listeners, %llu writer locks\n",
                 static_cast<unsigned long long>(total));
    for (unsigned i = 0; i < 32; ++i) {
        assert(listeners[i].calls == 4097 && listeners[i].value == 4095);
        table.close(table.context, i + 1, handles[i]);
        assert(listeners[i].releases == 1);
    }
    assert(host.originals == 4097 && total == 0);
}
#endif
}

int main() {
    requirements();
    sharing();
    concurrent_close();
#ifdef KILN_CATALOG_LOCKS
    no_writer_lock();
#endif
    std::puts("PASS catalog qualification, checked install, one physical dispatcher, exact tickets, faults and concurrent close");
}
