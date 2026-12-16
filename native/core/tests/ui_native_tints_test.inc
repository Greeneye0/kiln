// SPDX-License-Identifier: MIT
// Native descriptor copy, ordered tint rules and owner lifetime; no game executable runs.
static uint32_t tint_seen, tint_units, tint_player, tint_screen;
static void game_tint_options(void* out, void* descriptor, void*, void*) {
    std::memcpy(static_cast<uint8_t*>(out) + 0x30, static_cast<uint8_t*>(descriptor) + 0x48, 8);
}
static KilnResult KILN_CALL tint_rule(const KilnUiItemView* v, uint32_t* rgba, void* user) {
    if (v->size < sizeof *v) return KILN_ERR_INVALID_ARGUMENT;  // same guard as the managed bridge
    tint_seen = v->item; tint_units = v->units_per_charge; tint_player = v->local_player; tint_screen = v->screen.size;
    *rgba = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(user));
    return KILN_OK;
}
static void native_tints_tests() {
    fake::reset(); prime_bars();
    fake::rows.insert("ui.slots.tint");
    fake::symbols["ui/SlotAppearance"] = 0x140d1a430;
    fake::constants["ui/slot.tint"] = 0x48;           // client 26430625: the colour pair at +0x48
    fake::constants["ui/slot.appearanceEnd"] = 0x8c;  // and the descriptor read through +0x90
    set_installer(kListTints, &install_tints);
    env().call_tint = [](KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* u, KilnResult* rc) {
        try { *rc = fn(v, rgba, u); return true; } catch (...) { return false; }
    };
    const auto* t = tints_table();
    auto owner = fake::owner("mod:tint");
    auto r = reg_record();
    CHECK(t->subscribe(owner, 0, &tint_rule, reinterpret_cast<void*>(0x12345678), &r) == KILN_OK && r.ok,
          "native tint: registration installs its own capability and hook");
    g_tint_next = &game_tint_options;
    uint8_t view[0x48]{}; fill_view_bytes(view, 0x5000, 2, 0xAA, 4, 900, 0, 0);
    uint8_t descriptor[0x90]{}; put(descriptor, 0, addr(view));
    put(descriptor, 0x48, uint32_t{0xff112233}); put(descriptor, 0x4c, 0.75f);
    uint8_t before[0x90]; std::memcpy(before, descriptor, sizeof before);
    uint8_t output[0x98]{};
    tint_seen = 0; hk_tint_options(output, descriptor, nullptr, nullptr);
    uint32_t packed; std::memcpy(&packed, output + 0x30, 4);
    CHECK(packed == 0x78563412 && tint_seen == 0xAA,
          "native tint: canonical RGBA becomes game ABGR on the native background, with copied item identity");
    CHECK(tint_units == 64 && tint_player == 77 && tint_screen == sizeof(KilnUiScreen),
          "native tint: charge divisor, player and screen metadata follow the normal item-view contract");
    CHECK(std::memcmp(before, descriptor, sizeof before) == 0 && *reinterpret_cast<float*>(output + 0x34) == 0.75f,
          "native tint: no borrowed game memory changes and the game's colour strength survives");
    auto other = fake::owner("mod:later"); auto later = reg_record();
    t->subscribe(other, 0, &tint_rule, reinterpret_cast<void*>(0xAABBCCDD), &later);
    hk_tint_options(output, descriptor, nullptr, nullptr); std::memcpy(&packed, output + 0x30, 4);
    CHECK(packed == 0xDDCCBBAA, "native tint: later rules win deterministically");
    fake::revoke(other); owner_retired(other);
    hk_tint_options(output, descriptor, nullptr, nullptr); std::memcpy(&packed, output + 0x30, 4);
    CHECK(packed == 0x78563412, "native tint: a retiring owner's tint stops before its callback can run");
    t->unsubscribe(r.handle);
    hk_tint_options(output, descriptor, nullptr, nullptr); std::memcpy(&packed, output + 0x30, 4);
    CHECK(packed == 0xff112233, "native tint: removing all rules restores vanilla without a write-back");
    r = reg_record();
    CHECK(t->subscribe(0, 0, &tint_rule, nullptr, &r) == KILN_ERR_INVALID_ARGUMENT && !r.ok,
          "native tint: owner zero is refused");
}

// Client 27054636: the slot descriptor has a field more before the colour. SlotAppearance reads the colour pair at
// +0x50 and the descriptor through +0x98 (its furthest read a u32 at +0x94); both come from sigdb per build
// (@ui/SlotAppearance.fields). The copy the game gets must hold every byte it reads, and the tint lands where it reads.
static uint32_t tint_game_before, tint_game_end;
static void game_tint_options_27054636(void* out, void* descriptor, void*, void*) {
    std::memcpy(static_cast<uint8_t*>(out) + 0x30, static_cast<uint8_t*>(descriptor) + 0x50, 8);
    std::memcpy(&tint_game_before, static_cast<uint8_t*>(descriptor) + 0x48, 4);
    std::memcpy(&tint_game_end, static_cast<uint8_t*>(descriptor) + 0x94, 4);
}
static bool tint_installs_with(int64_t tint, int64_t end) {
    fake::reset(); prime_bars();
    fake::rows.insert("ui.slots.tint");
    fake::symbols["ui/SlotAppearance"] = 0x140d32220;
    if (tint >= 0) fake::constants["ui/slot.tint"] = tint;
    if (end >= 0) fake::constants["ui/slot.appearanceEnd"] = end;
    set_installer(kListTints, &install_tints);
    env().call_tint = [](KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* u, KilnResult* rc) {
        try { *rc = fn(v, rgba, u); return true; } catch (...) { return false; }
    };
    auto r = reg_record();
    tints_table()->subscribe(fake::owner("mod:tint-build"), 0, &tint_rule, reinterpret_cast<void*>(0x12345678), &r);
    return r.ok != 0;
}
static void native_tints_build_tests() {
    CHECK(tint_installs_with(0x50, 0x94), "native tint 27054636: installs with the build's colour and extent");
    g_tint_next = &game_tint_options_27054636;
    uint8_t view[0x48]{}; fill_view_bytes(view, 0x5000, 2, 0xAA, 4, 900, 0, 0);
    uint8_t descriptor[0x98]{}; put(descriptor, 0, addr(view));
    put(descriptor, 0x48, uint32_t{0xdeadbeef});  // the field before the colour now
    put(descriptor, 0x50, uint32_t{0xff112233}); put(descriptor, 0x54, 0.5f);
    put(descriptor, 0x94, uint32_t{0x5a5a5a5a});  // the furthest u32 SlotAppearance reads
    uint8_t before[0x98]; std::memcpy(before, descriptor, sizeof before);
    uint8_t output[0x98]{};
    tint_seen = 0; tint_game_before = tint_game_end = 0;
    hk_tint_options(output, descriptor, nullptr, nullptr);
    uint32_t packed; std::memcpy(&packed, output + 0x30, 4);
    CHECK(packed == 0x78563412 && tint_seen == 0xAA, "native tint 27054636: the tint is in the colour the game reads (+0x50)");
    CHECK(tint_game_before == 0xdeadbeef && *reinterpret_cast<float*>(output + 0x34) == 0.5f,
          "native tint 27054636: the field before the colour and the strength reach the game unchanged");
    CHECK(tint_game_end == 0x5a5a5a5a, "native tint 27054636: the copy covers the descriptor through its furthest read");
    CHECK(std::memcmp(before, descriptor, sizeof before) == 0, "native tint 27054636: no borrowed game memory changes");
    CHECK(!tint_installs_with(-1, 0x94) && !tint_installs_with(0x50, -1),
          "native tint: refused when the build's colour or extent did not resolve");
    CHECK(!tint_installs_with(0x4, 0x94), "native tint: refused when the colour overlaps the view pointer");
    CHECK(!tint_installs_with(0x94, 0x90), "native tint: refused when the colour pair lies past the game's reads");
    CHECK(!tint_installs_with(0x50, 0x1000), "native tint: refused when the descriptor is larger than Kiln's copy");
}

// Lock-free snapshot caching, zero-provider early-out before SEH reads, owner_alive registry_version caching,
// and re-entrant subscribe/unsubscribe + nested providers_fast safety.
static void native_tints_perf_and_reentrancy_tests() {
    fake::reset(); prime_bars();
    fake::rows.insert("ui.slots.tint");
    fake::symbols["ui/SlotAppearance"] = 0x140d1a430;
    fake::constants["ui/slot.tint"] = 0x48;
    fake::constants["ui/slot.appearanceEnd"] = 0x8c;
    set_installer(kListTints, &install_tints);
    env().call_tint = [](KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* u, KilnResult* rc) {
        try { *rc = fn(v, rgba, u); return true; } catch (...) { return false; }
    };
    static int s_reads = 0;
    static int s_owner_alive_calls = 0;
    const auto orig_read = env().read;
    const auto orig_alive = env().owner_alive;
    env().read = [](void* dst, uintptr_t src, size_t n) {
        ++s_reads;
        if (!src) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    env().owner_alive = [](KilnOwner o) {
        ++s_owner_alive_calls;
        return fake::alive.count(o) != 0;
    };

    const auto* t = tints_table();
    auto owner = fake::owner("mod:perf-tint");
    auto r = reg_record();
    CHECK(t->subscribe(owner, 0, &tint_rule, reinterpret_cast<void*>(0x11223344), &r) == KILN_OK && r.ok,
          "tint perf: subscribe succeeds");
    g_tint_next = &game_tint_options;

    uint8_t view[0x48]{}; fill_view_bytes(view, 0x5000, 2, 0xAA, 4, 900, 0, 0);
    uint8_t descriptor[0x90]{}; put(descriptor, 0, addr(view));
    put(descriptor, 0x48, uint32_t{0xff112233}); put(descriptor, 0x4c, 0.75f);
    uint8_t output[0x98]{};

    // 1. Steady-state calls reuse thread-local snapshot and cached owner_alive without calling env().owner_alive again.
    s_owner_alive_calls = 0;
    for (int i = 0; i < 20; ++i) {
        hk_tint_options(output, descriptor, nullptr, nullptr);
    }
    uint32_t packed = 0;
    std::memcpy(&packed, output + 0x30, 4);
    CHECK(packed == 0x44332211 && s_owner_alive_calls == 0,
          "tint perf: steady registry_version skips env().owner_alive mutex probes completely");

    // 2. Unsubscribing to 0 providers returns BEFORE performing either SEH env().read copy,
    //    and providers_fast()/providers() release the cached thread-local ProviderList snapshot.
    CHECK(thread_snap_slot(kListTints).snap != nullptr && (t_cached_mask & (uint32_t{1} << kListTints)) != 0,
          "tint perf: steady dispatch populated thread-local ProviderList snapshot");
    CHECK(t->unsubscribe(r.handle) == KILN_OK, "tint perf: unsubscribe succeeds");
    s_reads = 0;
    hk_tint_options(output, descriptor, nullptr, nullptr);
    std::memcpy(&packed, output + 0x30, 4);
    CHECK(s_reads == 0 && packed == 0xff112233,
          "tint perf: 0 tint providers bails out before any SEH env().read call");
    CHECK(providers_fast(kListTints).empty() && thread_snap_slot(kListTints).snap == nullptr &&
              (t_cached_mask & (uint32_t{1} << kListTints)) == 0,
          "tint perf: providers_fast releases thread-local snapshot once list drains to 0");

    // 3. Revoking owner without owner_retired (registry_version bumped only) bails out BEFORE env().read.
    auto owner_rev = fake::owner("mod:perf-rev");
    auto r_rev = reg_record();
    CHECK(t->subscribe(owner_rev, 0, &tint_rule, reinterpret_cast<void*>(0x22334455), &r_rev) == KILN_OK && r_rev.ok,
          "tint perf: subscribe revocable owner");
    hk_tint_options(output, descriptor, nullptr, nullptr);  // populate TLS snapshot before revoking
    CHECK(thread_snap_slot(kListTints).snap != nullptr, "tint perf: revocable owner cached in TLS snapshot");
    fake::alive.erase(owner_rev);
    ++fake::version;  // no owner_retired() call: tests prune_if_moved + owner_alive cache invalidation
    s_reads = 0;
    s_owner_alive_calls = 0;
    hk_tint_options(output, descriptor, nullptr, nullptr);
    std::memcpy(&packed, output + 0x30, 4);
    CHECK(s_reads == 0 && s_owner_alive_calls > 0 && packed == 0xff112233 &&
              thread_snap_slot(kListTints).snap == nullptr,
          "tint perf: registry_version bump invalidates cache, prunes dead owner, releases TLS snap, and skips SEH reads");

    // 4. Re-entrant self-unsubscribe + sibling-unsubscribe + nested providers_fast while thread-local slot is pinned.
    struct ReentCtx {
        const KilnUiTintsApi* api = nullptr;
        KilnOwner owner = 0;
        KilnHandle h1 = 0, h2 = 0, h3 = 0;
        int c1 = 0, c2 = 0, c3 = 0;
        size_t inner_size = 999;
    } rctx;
    rctx.api = t;
    rctx.owner = fake::owner("mod:reent");
    auto fn1 = [](const KilnUiItemView*, uint32_t* rgba, void* u) -> KilnResult {
        auto* c = static_cast<ReentCtx*>(u);
        ++c->c1;
        c->api->unsubscribe(c->h1);
        c->api->unsubscribe(c->h2);
        KilnUiRegistration r3{};
        r3.size = sizeof r3;
        c->api->subscribe(c->owner, 0,
                          +[](const KilnUiItemView*, uint32_t* rgba2, void* u2) -> KilnResult {
                              ++static_cast<ReentCtx*>(u2)->c3;
                              *rgba2 = 0x55667788u;
                              return KILN_OK;
                          },
                          c, &r3);
        c->h3 = r3.handle;
        // Nested providers_fast while outer build_tinted_copy pins the thread-local slot: must return updated snapshot safely.
        const auto inner = providers_fast(kListTints);
        c->inner_size = inner->size();
        *rgba = 0x10203040u;
        return KILN_OK;
    };
    auto fn2 = [](const KilnUiItemView*, uint32_t* rgba, void* u) -> KilnResult {
        ++static_cast<ReentCtx*>(u)->c2;
        *rgba = 0x99887766u;
        return KILN_OK;
    };
    auto rr1 = reg_record(), rr2 = reg_record();
    CHECK(t->subscribe(rctx.owner, 0, +fn1, &rctx, &rr1) == KILN_OK && rr1.ok, "tint re-entrancy: sub 1");
    CHECK(t->subscribe(rctx.owner, 0, +fn2, &rctx, &rr2) == KILN_OK && rr2.ok, "tint re-entrancy: sub 2");
    rctx.h1 = rr1.handle;
    rctx.h2 = rr2.handle;

    hk_tint_options(output, descriptor, nullptr, nullptr);
    std::memcpy(&packed, output + 0x30, 4);
    CHECK(rctx.c1 == 1 && rctx.c2 == 0 && rctx.c3 == 0 && rctx.inner_size == 1 && packed == 0x40302010u,
          "tint re-entrancy: self ran, unsubscribed sibling skipped, pinned outer snapshot intact, nested providers_fast fresh");

    hk_tint_options(output, descriptor, nullptr, nullptr);
    std::memcpy(&packed, output + 0x30, 4);
    CHECK(rctx.c1 == 1 && rctx.c2 == 0 && rctx.c3 == 1 && packed == 0x88776655u,
          "tint re-entrancy: next call refreshes thread-local cache and runs newly subscribed provider");
    t->unsubscribe(rctx.h3);

    env().read = orig_read;
    env().owner_alive = orig_alive;
}
