// SPDX-License-Identifier: MIT
// Exercise the real journal table entry and watch book with synthetic owner and hook services.
// The retirement subscription is process-wide, so the failed subscription runs in a separate process.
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
}  // namespace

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
    owners.grants = [](KilnOwner, uint32_t* out) -> KilnResult {
        if (throw_grants) throw std::bad_alloc();
        *out = 0;
        return grants_rc;
    };
    KilnApi api{};
    api.size = sizeof api;
    api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_HOOKS_SERVICE) return &hooks;
        if (n == KILN_OWNERS_INTERNAL_SERVICE) return &owners;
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
    std::puts("PASS journal admission and retirement");
}
