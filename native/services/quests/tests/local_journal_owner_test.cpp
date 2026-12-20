// SPDX-License-Identifier: MIT
// Exercise the real journal table entry and watch book with synthetic owner and hook services.
// The retirement subscription is process-wide, so the failed subscription runs in a separate process.
#include <cstdlib>
#include <latch>
#include <new>
#include <thread>

#include "../knowledge.cpp"

using namespace kiln::knowledge;

namespace {
KilnOwnersInternalApi owners{};
KilnHooksApi hooks{};
KilnOwnerRetiringFn retire = nullptr;
bool fail_subscription = false;
KilnResult grants_rc = KILN_OK;
bool throw_grants = false;
uint32_t subscriptions = 0;
std::latch checked(1), resume(1);
thread_local bool fail_allocation = false;
thread_local unsigned failed_allocations = 0;
uint32_t lookups = 0, resolutions = 0;
}  // namespace

// Fail every allocation during retirement. Only the journal's record of the retiring id
// should need one. Its fallback checks the registry again under the book lock.
void* operator new(std::size_t n) {
    if (fail_allocation) {
        ++failed_allocations;
        throw std::bad_alloc();
    }
    if (void* p = std::malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
[[gnu::noinline]] void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, std::size_t) noexcept { operator delete(p); }

#define CHECK(c) do { if (!(c)) { std::fprintf(stderr, "FAIL %d: %s\n", __LINE__, #c); return 1; } } while (0)

int main(int argc, char**) {
    fail_subscription = argc > 1;
    hooks.header = {sizeof hooks, 2};
    hooks.subscribe_owner_retiring = [](KilnOwner, KilnOwnerRetiringFn fn, void*, KilnHandle* out) -> KilnResult {
        ++subscriptions;
        if (fail_subscription) return KILN_ERR_INTERNAL;
        retire = fn;
        *out = 1;
        return KILN_OK;
    };
    owners.header = {sizeof owners, 2};
    owners.grants = [](KilnOwner owner, uint32_t* out) -> KilnResult {
        if (throw_grants) throw std::bad_alloc();
        *out = 0;
        if (owner == 9) {
            checked.count_down();
            resume.wait();
        }
        if (owner >= 10 && ++lookups == 2) return owner == 10 ? KILN_ERR_UNAVAILABLE : KILN_ERR_REVOKED;
        return grants_rc;
    };
    KilnApi api{};
    api.size = sizeof api;
    api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_HOOKS_SERVICE) return &hooks;
        if (n == KILN_OWNERS_INTERNAL_SERVICE) {
            ++resolutions;
            return &owners;
        }
        return nullptr;
    };
    g_api = &api;
    KilnKnowledgeQuery query{};
    query.id = 1;
    uint64_t id = 99;
    auto start = [&](KilnOwner owner) { return t_local_watch(owner, &query, 1, KILN_KNOW_MODE_SHARED, &id); };
    CHECK(start(0) == KILN_OK && id && !subscriptions);
    CHECK(local_unwatch(id) == KILN_OK);
    if (fail_subscription) {
        const auto result = start(7);
        CHECK(!retire && subscriptions == 1);
        CHECK(result == KILN_ERR_INTERNAL && !id);
        CHECK(start(8) == KILN_ERR_INTERNAL && !id);
        std::puts("PASS journal without a retirement observer");
        return 0;
    }
    grants_rc = KILN_ERR_INTERNAL;
    const auto result = start(7);
    CHECK(retire && subscriptions == 1);
    CHECK(result == KILN_ERR_INTERNAL && !id);
    throw_grants = true;
    CHECK(start(7) == KILN_ERR_INTERNAL && !id);
    throw_grants = false;
    grants_rc = KILN_ERR_REVOKED;
    CHECK(start(7) == KILN_ERR_REVOKED && !id);
    grants_rc = KILN_OK;
    CHECK(start(7) == KILN_OK && id && subscriptions == 1);
    retire(7, nullptr);
    CHECK(local_unwatch(id) == KILN_ERR_NOT_FOUND);
    CHECK(start(7) == KILN_ERR_REVOKED && !id);
    CHECK(start(8) == KILN_OK && id && local_unwatch(id) == KILN_OK);
    // An unload on another thread wins even if the in-progress lookup already saw a live owner.
    KilnResult late = KILN_OK;
    std::thread registering([&] { late = start(9); });
    checked.wait();
    retire(9, nullptr);
    resume.count_down();
    registering.join();
    CHECK(late == KILN_ERR_REVOKED && !id);
    auto unload = [](KilnOwner owner) {
        failed_allocations = 0;
        fail_allocation = true;
        try {
            retire(owner, nullptr);
        } catch (...) {
            retire = nullptr;  // the registry removes a faulting observer
        }
        fail_allocation = false;
        return retire && failed_allocations == 1;
    };
    CHECK(unload(11));
    CHECK(start(10) == KILN_ERR_INTERNAL && !id && lookups == 2);
    lookups = 0;
    CHECK(start(11) == KILN_ERR_REVOKED && !id && lookups == 2);
    CHECK(start(8) == KILN_OK && id && local_unwatch(id) == KILN_OK);
    // On a hosting client this observer also retires catch-ups and experience guards.
    // The registry removes an observer that throws, stranding later owners' journal watches.
    CHECK(start(3) == KILN_OK);
    const auto first = id;
    CHECK(start(4) == KILN_OK);
    const auto second = id;
    const KilnKnowledgeEntry entry{19, 1};
    KilnKnowledgeCatchUpRequest request{sizeof request, 1, &entry, 1, 0, 1, 0};
    uint64_t live = 0, finished = 0, other = 0;
    CHECK(g_book.add(3, &request, 1, &live) == KILN_OK);
    CHECK(g_book.add(3, &request, 1, &finished) == KILN_OK && g_book.cancel(finished, 2) == KILN_OK);
    CHECK(g_book.add(4, &request, 1, &other) == KILN_OK);
    g_cu_live = g_book.live_count();
    g_cu_notes = {{3}, {4}};
    g_cu_notes_count = 2;
    g_step = 3;
    g_guard_sets[{3, 1}] = {10, 20};
    g_guard_sets[{3, 2}] = {40};
    g_guard_sets[{4, 1}] = {20, 30};
    g_guard_sets[{4, 3}] = {10};
    for (unsigned block = 0; block < 3; ++block) guard_rebuild_locked(block);
    CHECK(unload(3));
    KilnKnowledgeLocalInfo info{};
    info.size = sizeof info;
    CHECK(local_read(first, nullptr, 0, &info) == KILN_ERR_NOT_FOUND);
    CHECK(local_read(second, nullptr, 0, &info) == KILN_OK);
    KilnKnowledgeCatchUpStatus s{};
    CHECK(g_book.status(live, &s) == KILN_OK && s.state == KILN_KNOW_CATCHUP_CANCELLED && s.finished_step == 3);
    CHECK(std::string_view(s.reason) == "the calling mod unloaded");
    CHECK(g_book.status(finished, &s) == KILN_OK && s.finished_step == 2 && std::string_view(s.reason) == "cancelled");
    CHECK(g_book.status(other, &s) == KILN_OK && s.state == KILN_KNOW_CATCHUP_WAITING);
    CHECK(g_cu_notes_count == 1 && g_cu_notes.size() == 1 && g_cu_notes.front().owner == 4);
    CHECK(g_guard_count == 3 && g_guard_players == 5 && g_guard_ids[1].empty());
    CHECK(!g_guard_ids[0].contains(10) && g_guard_ids[0].contains(20) && g_guard_ids[0].contains(30));
    CHECK(g_guard_ids[2].contains(10));
    CHECK(unload(4));
    CHECK(local_read(second, nullptr, 0, &info) == KILN_ERR_NOT_FOUND);
    CHECK(g_guard_count == 0 && g_guard_players == 0 && g_guard_sets.empty());
    CHECK(g_cu_notes_count == 0 && g_cu_notes.empty());
    CHECK(g_cu_live && g_book.live_count() == 0);  // Post still needs to retire the final statuses
    CHECK(g_book.retire() == 3 && g_book.status(other, &s) == KILN_OK && s.state == KILN_KNOW_CATCHUP_CANCELLED);
    CHECK(resolutions == 1 && subscriptions == 1);
    std::puts("PASS journal admission and retirement");
}
