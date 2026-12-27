// SPDX-License-Identifier: MIT
// Included by chain_test.cpp. Kiln's real registry, wrap_call and hook engine, with stand-ins for
// the game, sigdb, the mods and the service's update callback.
namespace named {
using Update = void (*)(void*);
struct Mapping {
    bool cleared = false;
    bool seen = false;
    int updates = 0, site = 0;
    std::string trace;
};
__declspec(noinline) void update(void* p) {
    auto& m = *static_cast<Mapping*>(p);
    m.seen = m.cleared;
    ++m.updates;
    m.trace += 'G';
}
__declspec(noinline) void world(void* p) { update(p); static_cast<Mapping*>(p)->site = 1; }
__declspec(noinline) void client(void* p) { update(p); static_cast<Mapping*>(p)->site = 2; }
__declspec(noinline) void create(void* p) { update(p); static_cast<Mapping*>(p)->site = 3; }
__declspec(noinline) void unnamed(void* p) { update(p); static_cast<Mapping*>(p)->site = 4; }

uint8_t* call_of(Update site) {
    auto* code = reinterpret_cast<uint8_t*>(site);
    for (size_t i = 0; i < 48; ++i)
        if (jumppatch::CallTarget(code + i) == reinterpret_cast<void*>(&update)) return code + i;
    return nullptr;
}
uint8_t *a, *b, *c;
constexpr std::string_view kWorld = "world.shroudStep#update", kClient = "world.shroudClientStep#update",
                           kCreate = "world.shroudCreate#update";
std::map<std::string_view, uintptr_t> symbols;
unsigned lookups = 0, writes = 0;
constexpr KilnOwner kRefused = 36;
KilnStr str(std::string_view s) { return {s.data(), s.size()}; }
KilnResult KILN_CALL symbol(KilnStr name, uintptr_t* out) {
    ++lookups;
    const auto it = symbols.find({name.ptr, name.len});
    if (it == symbols.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
kiln::gate::GameFunctionsEnv environment() {
    kiln::gate::GameFunctionsEnv e{};
    e.side = KILN_SIDE_CLIENT;
    e.image_base = g_image_lo;
    e.image_size = g_image_hi - g_image_lo;
    e.owner_alive = [](void*, KilnOwner o) { return owner_alive(o); };
    e.owner_name = [](void*, KilnOwner o) { return owner_name(o); };
    e.resolve_symbol = [](void*, std::string_view s, uintptr_t* out) {
        auto it = symbols.find(s);
        if (it == symbols.end()) return false;
        *out = it->second;
        return true;
    };
    e.install_call = [](void*, KilnOwner owner, uintptr_t site, uintptr_t callee, const KilnHookOrder* order,
                        void* fn, void** next, KilnHandle* out, std::string* why) -> KilnResult {
        if (owner == kRefused) return KILN_ERR_UNAVAILABLE;
        return chain::install_call(owner, site, callee, order_of(order), fn, next, out, why);
    };
    e.remove_wrap = [](void*, KilnHandle link) { return chain::revoke(link); };
    e.call_order = [](void*, uintptr_t site, std::vector<KilnHandle>* out) {
        *out = chain::call_chain_of(site);
        return true;
    };
    e.call_blocker = [](void*, uintptr_t site, uintptr_t callee) { return chain::call_blocker(site, callee); };
    return e;
}

template<char Tag>
struct Redirect {
    static inline void* token;
    static inline Update next;
    static void run(void* p) {
        const bool active = hot::Enter(token);
        struct Leave { ~Leave() { hot::Leave(); } } leave;
        if (active) {
            auto& m = *static_cast<Mapping*>(p);
            m.trace += Tag;
            m.cleared = true;
        }
        next(p);
    }
    static bool install(const GreeneyeHost* h, uint8_t* call) {
        token = h->token;
        next = reinterpret_cast<Update>(h->redirectCall(call, reinterpret_cast<void*>(&run)));
        return next != nullptr;
    }
};

// A service at Kiln's default order. Overlay one id just as the Shroud service does and undo it after the game runs.
template<int Site>
struct Service {
    static inline void* next;
    static inline KilnHandle handle;
    static void run(void* p) {
        auto& m = *static_cast<Mapping*>(p);
        m.trace += 'K';
        const kq::shroud::Change change{1, false};
        kq::shroud::apply(&change, 1, [&](uint32_t) { return m.cleared; },
                          [&](uint32_t, bool clear) { m.cleared = clear; return true; },
                          [&] { reinterpret_cast<Update>(next)(p); });
        m.trace += 'R';
    }
    static bool install(const KilnGateFunctionsApi* gf, std::string_view name) {
        return gf->wrap_call(1, str(name), nullptr, reinterpret_cast<void*>(&run), &next, &handle) == KILN_OK;
    }
};

KilnGameCallPointLink link(const KilnGateFunctionsApi* gf, std::string_view name, uint32_t index) {
    KilnGameCallPointLink l{};
    l.size = sizeof l;
    gf->call_link(str(name), index, &l);
    return l;
}
std::string trace(Update site) {
    Mapping m;
    if (site) site(&m);
    return m.trace;
}
bool original(uint8_t* site) {
    uint8_t bytes[5];
    return file_bytes(reinterpret_cast<uintptr_t>(site), bytes, sizeof bytes) && !std::memcmp(bytes, site, sizeof bytes);
}
void reloads(const KilnGateFunctionsApi* gf, gh::Mod& mod) {
    const auto held = link(gf, kWorld, 0).handle;
    check(!mod.reload([](const GreeneyeHost* h) {
              const bool ok = Redirect<'f'>::install(h, a) && Redirect<'x'>::install(h, c);
              check(ok && trace(create) == "G" && trace(Redirect<'x'>::next) == "G",
                    "a new link passes through and its original works during staging");
              return false;
          }), "a reload declines after rebinding a call and adding a second");
    check(original(c) && !link(gf, kCreate, 0).handle && trace(Redirect<'x'>::next) == "G" &&
              trace(world) == "aKGR" && trace(client) == "bKGR",
          "the declined link is gone, its original works and the previous detours survived");

    auto* previous = mod.mod->active.load();
    auto* replacement = mod.generation([](const GreeneyeHost* h) {
        return Redirect<'1'>::install(h, a) && Redirect<'2'>::install(h, a) && Redirect<'3'>::install(h, c);
    });
    mod.mod->pending = replacement;
    const bool active = hot::Enter(previous);
    hot::Poll();
    check(active && mod.mod->active.load() == previous && trace(world) == "aKGR" && trace(client) == "bKGR" &&
              trace(create) == "G", "a lease holds the whole reload back");
    hot::Leave();
    hot::Poll();
    check(mod.mod->active.load() == replacement && trace(world) == "21KGR" && trace(client) == "KGR" &&
              trace(create) == "3G", "one swap binds both redirects newest first, adds one site and drops another");
    check(held && link(gf, kWorld, 1).handle == held && link(gf, kClient, 0).handle == Service<2>::handle &&
              !link(gf, kClient, 1).handle && trace(Redirect<'b'>::next) == "KGR",
          "the kept link stays and the dropped one leaves only the service and a callable original");

    gh::g_owners["second"] = 32;
    gh::Mod second("second");
    check(second.start([](const GreeneyeHost* h) { return Redirect<'s'>::install(h, a); }) &&
              trace(world) == "s21KGR" && trace(Redirect<'s'>::next) == "21KGR",
          "a second mod runs outside both redirects and calls on once");
    check(mod.reload([](const GreeneyeHost*) { return true; }) && trace(world) == "sKGR" &&
              trace(create) == "G" && original(c) && !link(gf, kCreate, 0).handle,
          "dropping all redirects leaves the second mod and service, and gives an unused call back");
    check(gf->revoke_owner(32) == 1 && trace(world) == "KGR" && trace(Redirect<'s'>::next) == "KGR",
          "retiring a mod's owner takes only its wrapper out");
    check(gf->unsubscribe(Service<1>::handle) == KILN_OK && gf->unsubscribe(Service<2>::handle) == KILN_OK &&
              original(a) && original(b) && !writes, "the services leave, both original instructions are back");
}

__declspec(noinline) void other(void* p) { static_cast<Mapping*>(p)->trace += 'O'; }
void tapped_call(const KilnGateFunctionsApi* gf) {
    static int taps = 0;
    KilnHandle tap = 0;
    const auto site = reinterpret_cast<uintptr_t>(c);
    check(chain::install_mid(1, site, {}, [](KilnRegisters*, void*) { ++taps; }, nullptr, &tap) == KILN_OK &&
              c[0] != 0xE8, "a Kiln tap has moved the call");
    gh::Mod mod("tapped");
    check(mod.start([](const GreeneyeHost* h) { return Redirect<'t'>::install(h, c); }) &&
              trace(create) == "tG" && taps == 1 && link(gf, kCreate, 0).handle && !writes,
          "a named redirect runs behind the tap without touching its bytes");
    check(mod.reload([](const GreeneyeHost*) { return true; }) && trace(create) == "G" &&
              taps == 2 && !link(gf, kCreate, 0).handle, "the tap survives removal of the redirect");
    chain::revoke(tap);
    chain::take_off_idle(site, 5);
}

void fallbacks(const KilnApi& api, const KilnGateFunctionsApi* gf) {
    gh::g_owners["revoked"] = kDeadOwner;
    gh::Mod dead("revoked");
    check(!dead.start([](const GreeneyeHost* h) { return Redirect<'d'>::install(h, c); }) && original(c),
          "a revoked owner cannot bypass refusal with a jump");
    gh::Mod declined("declined");
    check(!declined.start([](const GreeneyeHost* h) {
              Redirect<'e'>::install(h, c);
              return false;
          }) && !link(gf, kCreate, 0).handle && original(c) && trace(Redirect<'e'>::next) == "G",
          "a declined first start also leaves no link or patch");
    tapped_call(gf);

    const auto delta = static_cast<int32_t>(reinterpret_cast<uintptr_t>(&other) - reinterpret_cast<uintptr_t>(a + 5));
    gh::Mod changed("changed");
    check(jumppatch::Write(a + 1, &delta, sizeof delta) &&
              changed.start([](const GreeneyeHost* h) { return Redirect<'m'>::install(h, a); }) &&
              trace(world) == "mO" && !link(gf, kWorld, 0).handle && kgreeneye::logged("changed: world.shroudStep#update") &&
              kgreeneye::logged("changed the call"),
          "a foreign call stays behind the mod's jump, with the reason logged");

    gh::g_owners["refused"] = kRefused;
    gh::Mod refused("refused"), later("later");
    check(refused.start([](const GreeneyeHost* h) {
              return Redirect<'p'>::install(h, b) && Redirect<'q'>::install(h, b);
          }) && later.start([](const GreeneyeHost* h) { return Redirect<'r'>::install(h, b); }) &&
              !link(gf, kClient, 0).handle && trace(client) == "rqpG" && kgreeneye::logged("wrap_call refused"),
          "a late refusal, a second staged redirect and another mod keep newest-first jumps");

    gh::Mod missing("missing");
    check(missing.start([](const GreeneyeHost* h) {
              D<23>::token = h->token;
              D<23>::orig = reinterpret_cast<Fn>(h->redirectCall(site_call(18), reinterpret_cast<void*>(&D<23>::fn)));
              return D<23>::orig != nullptr;
          }) && site18(2, 3) == want(18, 2, 3) + 1001 && kgreeneye::logged("was not found in this build"),
          "a call whose enclosing function is missing on this build still works");
    gh::Mod whole("whole");
    check(whole.start([](const GreeneyeHost* h) { return Redirect<'u'>::install(h, call_of(unnamed)); }) &&
              trace(unnamed) == "uG" && trace(create) == "G" && kgreeneye::logged("no named call"),
          "only the callee is listed: redirect just the requested call");
    KilnGateFunctionsApi old = *gf;
    old.header.size = offsetof(KilnGateFunctionsApi, wrap_call);
    gh::wire(&g_hooks_table, &api, &old);
    gh::Mod legacy("legacy");
    check(legacy.start([](const GreeneyeHost* h) { return Redirect<'l'>::install(h, c); }) &&
              trace(create) == "lG" && !link(gf, kCreate, 0).handle && kgreeneye::logged("no wrap_call"),
          "an older table keeps the redirect without using its missing tail");
    gh::wire(&g_hooks_table, &api, gf);
}

void scenario() {
    std::puts("== 11 named calls");
    a = call_of(world);
    b = call_of(client);
    c = call_of(create);
    check(a && b && c, "found three calls of the update");
    if (!a || !b || !c) return;
    symbols = {{"world/ShroudUpdate", reinterpret_cast<uintptr_t>(&update)},
               {"world/ShroudStep", reinterpret_cast<uintptr_t>(&world)},
               {"world/ShroudClientStep", reinterpret_cast<uintptr_t>(&client)},
               {"world/ShroudCreate", reinterpret_cast<uintptr_t>(&create)},
               {"world/ShroudStep.UpdateCall", reinterpret_cast<uintptr_t>(a)},
               {"world/ShroudClientStep.UpdateCall", reinterpret_cast<uintptr_t>(b)},
               {"world/ShroudCreate.UpdateCall", reinterpret_cast<uintptr_t>(c)},
               {"world/ShroudRootGone.ClearCall", reinterpret_cast<uintptr_t>(site_call(18))}};
    kiln::gate::GameFunctionsCore core(environment());
    const auto* gf = core.table();
    KilnApi api{};
    api.size = sizeof api;
    api.symbol = &symbol;
    gh::wire(&g_hooks_table, &api, gf);
    hot::SetNote([](const std::string&, uintptr_t, const uint8_t*, const uint8_t*, size_t) { ++writes; });
    check(!lookups && chain::call_chain_of(reinterpret_cast<uintptr_t>(a)).empty(),
          "no call lookup or link before a mod redirects a call");

    gh::g_owners["named"] = 31;
    gh::Mod mod("named");
    check(Service<2>::install(gf, kClient), "Kiln wraps the client call first");
    uint8_t kiln_bytes[5];
    std::memcpy(kiln_bytes, b, 5);
    check(mod.start([](const GreeneyeHost* h) {
              return Redirect<'a'>::install(h, a) && Redirect<'b'>::install(h, b);
          }), "a mod redirects both calls");
    check(Service<1>::install(gf, kWorld), "Kiln can wrap the world call after the mod");
    check(!writes && !std::memcmp(kiln_bytes, b, 5), "Greeneye wrote neither call, including the one Kiln wrapped first");
    const auto list = hook_list();
    check(list.find("named  (Kiln: world.shroudStep#update)") != std::string::npos &&
              list.find("named  (Kiln: world.shroudClientStep#update)") != std::string::npos,
          "hooks.txt names both shared calls");
    const auto mods = hot::Describe();
    check(mods.back().id == "named" && mods.back().chained == 2 && mods.back().hooks == 2 &&
              kgreeneye::logged("named: 2 hook(s) in Kiln's hook chain"), "status counts both as chained");
    for (const auto name : {kWorld, kClient}) {
        const auto outer = link(gf, name, 0);
        check(std::string(outer.owner) == "greeneye:named" && outer.priority == 1 && outer.newest_first &&
                  std::string(outer.label).find(name) != std::string::npos && std::string(link(gf, name, 1).owner) == "kiln-test",
              "the named call lists the mod before the service", std::string(name));
    }
    Mapping x, y, z;
    world(&x);
    client(&y);
    create(&z);
    check(x.trace == "aKGR" && x.updates == 1 && !x.seen && x.cleared, "mod first: the game sees Kiln's change, then the mod's id is restored", x.trace);
    check(y.trace == "bKGR" && y.updates == 1 && !y.seen && y.cleared, "service first: the same order and restoration", y.trace);
    check(z.trace == "G" && z.updates == 1 && !z.cleared, "another caller of the same update stays alone", z.trace);
    reloads(gf, mod);
    fallbacks(api, gf);
    hot::SetNote(nullptr);
    gh::wire(&g_hooks_table);
}
}  // namespace named
