// SPDX-License-Identifier: MIT
// Included by chain_test.cpp. Kiln's real registry, wrap_call and hook engine, with three calls to
// the same update in place of the game's. Only the symbol answers and the mods are stand-ins.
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
                        void* fn, void** next, KilnHandle* out, std::string* why) {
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
               {"world/ShroudCreate.UpdateCall", reinterpret_cast<uintptr_t>(c)}};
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
    hot::SetNote(nullptr);
    gh::wire(&g_hooks_table);
}
}  // namespace named
