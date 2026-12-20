// SPDX-License-Identifier: MIT
// Included by ui_values_test.cpp: localUi.provider's removal of a mod's own provider (v1-gate-local; ui_values_gate.h,
// ui_values_host.h). kiln.ui.values checks the handle, that the provider is live and the requester's, then calls Kiln.Ui's
// bound disposer with none of its locks held and checks the provider is gone. The disposer here stands in for Kiln.Ui's
// UiGateRemoval: it removes through the table's own unsubscribe, as the registration's Dispose does.
namespace gate_remove {
namespace gs = kiln::gate::schema;

// Run the real handlers over the same UI registry as the public thunks. Gate dispatch
// itself records the call, so no old-API note should come from either handler.
static void request(KilnOwner owner, uint32_t index, const std::string& args, uint32_t expected, const char* receipt) {
    gateact::Service svc{&sockets_set, &sockets_effective, &remove_for_gate};
    KilnGateBindWrite w{};
    w.owner = owner;
    const KilnGateKey key{sizeof(KilnGateKey), KILN_GATE_KEY_WORLD, 0, 0};
    gateact::act::Call call(gs::kLocalUiActions[index], index, key, w);
    std::string why;
    CHECK(gateact::act::parse(call.action, args, &call.args, &why), "gate: parsed %s (%s)", args.c_str(), why.c_str());
    const auto notes = g_gate_calls.size();
    (index == gs::kLocalUiActGemForge ? gateact::gem_forge : gateact::remove_provider)(&svc, call);
    CHECK(call.outcome == expected && call.receipt == receipt && g_gate_calls.size() == notes,
          "gate: %s answered once, receipt '%s', reason '%s'", args.c_str(), call.receipt.c_str(), call.reason.c_str());
}

static void masks() {
    SocketsFixture f;
    g_gate_calls.clear();
    env().gate_noted = &gate_recorder;
    CHECK(T()->gemforge_sockets(f.a, 2) == KILN_OK && g_gate_calls.size() == 1 && std::get<0>(g_gate_calls[0]) == f.a,
          "gate: the old call sets Equipment and records its owner");
    request(f.b, gs::kLocalUiActGemForge, R"({"categories":260})", KILN_GATE_APPLIED, R"({"categories":260,"effective":258})");
    CHECK((f.run() == std::pair<uint32_t, uint32_t>{262, 262}), "gate: both forge lists see both owners plus Weapons");
    fake::rows.erase("gems.sockets");
    request(f.b, gs::kLocalUiActGemForge, R"({"categories":1})", KILN_GATE_REFUSED, "");
    CHECK(sockets_effective() == 258, "gate: a failed replacement preserves both owners");
    request(f.b, gs::kLocalUiActGemForge, R"({"categories":0})", KILN_GATE_APPLIED, R"({"categories":0,"effective":2})");
    CHECK((f.run() == std::pair<uint32_t, uint32_t>{6, 6}), "gate: zero removes just the caller even when the row went off");
    fake::revoke(f.a);
    CHECK((f.run() == std::pair<uint32_t, uint32_t>{4, 4}), "gate: retirement restores the original masks");
    env().gate_noted = nullptr;
}

struct Disposer {
    int answer = 1;             // what it returns
    bool unsubscribe = true;    // removes the provider, as Dispose does
    bool reenter = false;       // registers a provider of its own mod while it runs (ProviderChanged's handlers may)
    std::vector<std::pair<KilnOwner, KilnHandle>> calls;
    KilnHandle made = 0;
};
Disposer g_d;
int32_t KILN_CALL dispose(KilnOwner requester, KilnHandle h, void* user) {
    auto* d = static_cast<Disposer*>(user);
    d->calls.emplace_back(requester, h);
    if (d->unsubscribe) T()->unsubscribe(h);
    if (d->reenter) {
        auto r = reg_record();
        T()->subscribe(requester, KUI_DETAIL, 0, &pass, nullptr, &r);  // the registry's lock is not held: no deadlock
        d->made = r.handle;
    }
    return d->answer;
}
int32_t KILN_CALL other_dispose(KilnOwner, KilnHandle, void*) { return 1; }
}  // namespace gate_remove

static void gate_remove_tests() {
    using namespace gate_remove;
    using kiln::uivalues::GateRemove;
    masks();
    prime_bars();
    gate_disposer_reset_for_tests();
    g_d = Disposer{};
    const KilnOwner mine = fake::owner("mod:remover"), theirs = fake::owner("mod:other");
    auto r1 = reg_record(), r2 = reg_record(), r3 = reg_record();
    CHECK(T()->subscribe(mine, KUI_DETAIL, 0, &pass, nullptr, &r1) == KILN_OK && r1.ok &&
              T()->subscribe(theirs, KUI_DETAIL, 0, &pass, nullptr, &r2) == KILN_OK && r2.ok &&
              T()->subscribe(mine, KUI_SLOT, 0, &pass, nullptr, &r3) == KILN_OK && r3.ok,
          "gate remove: three providers register");
    // the handle is beyond 2^53: a JSON number would lose it (the Gate takes it as decimal text)
    CHECK(r1.handle > (1ull << 53), "gate remove: a kiln.ui.values handle needs more than a double's 53 bits");
    const uint32_t live = live_providers();

    // before Kiln.Ui bound its disposer: refused, nothing done
    CHECK(remove_for_gate(mine, r1.handle) == GateRemove::NoDisposer && live_providers() == live,
          "gate remove: no disposer bound yet: refused, the provider stays");
    // the host table: Kiln.Ui's binding, client only, the first bind for the process
    const KilnUiValuesHostApi* host = host_table();
    CHECK(host && host->header.size == sizeof(KilnUiValuesHostApi) && host->header.version == KILN_UI_VALUES_HOST_VERSION &&
              host->bind_gate_disposer,
          "gate remove: kiln.internal.ui.values.host v1, exact");
    fake::client_side = false;
    CHECK(!host_table() && host->bind_gate_disposer(&dispose, &g_d) == KILN_ERR_UNAVAILABLE,
          "gate remove: a server has no host table and binds nothing");
    fake::client_side = true;
    CHECK(host->bind_gate_disposer(nullptr, &g_d) == KILN_ERR_INVALID_ARGUMENT, "gate remove: a NULL disposer is refused");
    CHECK(host->bind_gate_disposer(&dispose, &g_d) == KILN_OK && host->bind_gate_disposer(&dispose, &g_d) == KILN_OK,
          "gate remove: Kiln.Ui binds (the same bind again is fine)");
    CHECK(host->bind_gate_disposer(&other_dispose, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "gate remove: another disposer is refused: the first bind stays for the process");

    // refused before anything is called or changed
    CHECK(remove_for_gate(mine, 0) == GateRemove::NotFound && remove_for_gate(mine, 12345) == GateRemove::NotFound &&
              remove_for_gate(mine, (0x1234ull << 48) | (r1.handle & ((1ull << 48) - 1))) == GateRemove::NotFound &&
              g_d.calls.empty(),
          "gate remove: 0, a small number and another service's tag are no kiln.ui.values handle: nothing called");
    CHECK(remove_for_gate(mine, r2.handle) == GateRemove::NotOwn && g_d.calls.empty() && live_providers() == live,
          "gate remove: another mod's provider: refused before the disposer, it stays");
    CHECK(remove_for_gate(mine, r1.handle + 100000) == GateRemove::NotFound && g_d.calls.empty(),
          "gate remove: a handle never given: not found");

    // the requester's own: disposed through Kiln.Ui, gone
    env().gate_noted = &gate_recorder;
    const auto args = "{\"handle\":\"" + std::to_string(r1.handle) + "\"}";
    request(theirs, gs::kLocalUiActProvider, args, KILN_GATE_REFUSED, "");
    request(mine, gs::kLocalUiActProvider, args, KILN_GATE_APPLIED, R"({"removed":true})");
    request(mine, gs::kLocalUiActProvider, args, KILN_GATE_REFUSED, "");
    env().gate_noted = nullptr;
    CHECK(g_d.calls.size() == 1 && g_d.calls[0].first == mine &&
              g_d.calls[0].second == r1.handle && live_providers() == live - 1,
          "gate remove: the requester's own provider is disposed by Kiln.Ui (requester and handle passed) and gone");
    // stale: removed already (its handle is never given again)
    CHECK(remove_for_gate(mine, r1.handle) == GateRemove::NotFound && g_d.calls.size() == 1,
          "gate remove: a removed handle is stale: not found, the disposer is not called again");
    auto again = reg_record();
    CHECK(T()->subscribe(mine, KUI_DETAIL, 0, &pass, nullptr, &again) == KILN_OK && again.handle != r1.handle &&
              remove_for_gate(mine, r1.handle) == GateRemove::NotFound,
          "gate remove: a new provider gets a new handle: the stale one still finds nothing");

    // Kiln.Ui keeps no registration of it (an observer, a tint, a native plugin's own): nothing done
    g_d.answer = 0, g_d.unsubscribe = false;
    CHECK(remove_for_gate(mine, r3.handle) == GateRemove::Unbridged && live_providers() == live,
          "gate remove: Kiln.Ui disposes nothing (none of its registrations): refused, the provider stays");
    // Kiln.Ui's own record names another mod: nothing done
    g_d.answer = 2;
    CHECK(remove_for_gate(mine, r3.handle) == GateRemove::NotOwn, "gate remove: Kiln.Ui's record is another mod's: refused");
    // the disposal threw (Kiln.Ui logged it)
    g_d.answer = -1;
    CHECK(remove_for_gate(mine, r3.handle) == GateRemove::Faulted, "gate remove: a disposal that threw is reported");
    // Kiln.Ui disposed its record, but the provider is still live here
    g_d.answer = 1;
    CHECK(remove_for_gate(mine, r3.handle) == GateRemove::Kept, "gate remove: disposed but still live: reported, not applied");
    // removed meanwhile (its own Dispose, its mod's unload): the disposer found nothing and it is gone
    g_d.answer = 0, g_d.unsubscribe = true;
    CHECK(remove_for_gate(mine, r3.handle) == GateRemove::Raced && live_providers() == live - 1,
          "gate remove: removed meanwhile: reported as raced");

    // reentrant: the disposer (ProviderChanged's handlers) registers a provider and asks for another removal
    g_d = Disposer{};
    g_d.reenter = true;
    auto r5 = reg_record();
    T()->subscribe(mine, KUI_DETAIL, 0, &pass, nullptr, &r5);
    CHECK(r5.ok && remove_for_gate(mine, r5.handle) == GateRemove::Removed && g_d.made != 0 &&
              remove_for_gate(mine, g_d.made) == GateRemove::Removed,
          "gate remove: the disposer may register (and a later request removes that) with no lock held");

    // a revoked owner's providers are gone: its handles are not found
    auto r6 = reg_record();
    const KilnOwner leaving = fake::owner("mod:leaving");
    CHECK(T()->subscribe(leaving, KUI_DETAIL, 0, &pass, nullptr, &r6) == KILN_OK && r6.ok, "gate remove: a provider of a mod that leaves");
    fake::revoke(leaving);
    g_d = Disposer{};
    CHECK(remove_for_gate(leaving, r6.handle) == GateRemove::NotFound && g_d.calls.empty(),
          "gate remove: a revoked mod's provider is pruned: not found, nothing called");
    gate_disposer_reset_for_tests();
}
