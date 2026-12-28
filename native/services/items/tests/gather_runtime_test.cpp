// SPDX-License-Identifier: MIT
// kiln.gather as kiln-items.dll runs it: the real gather.cpp (its hooks, its table, its capability row) over a fake KilnApi and
// frames laid out as the game's reward code has them (docs/re/gathering.md). The fake game below hands out what the frames say
// after each hook, the way the game's own code goes on from there. Host, ASan/UBSan; no game.
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "../gather.cpp"
#include "gf_test_shim.h"

namespace {
using namespace kitems;
int failures = 0;
void check(bool ok, const char* why) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", why);
    failures += !ok;
}

// ---- items ----
struct Item {
    uint8_t guid[16];
    uint32_t id;
    uint16_t stack;
};
Item make_item(uint8_t seed, uint16_t stack) {
    Item i{};
    uint32_t h = 0x811c9dc5u;
    for (size_t b = 0; b < 16; ++b) i.guid[b] = static_cast<uint8_t>(seed + b), h = (h ^ i.guid[b]) * 0x01000193u;
    i.id = h, i.stack = stack;
    return i;
}
const Item kLog = make_item(1, 100), kResin = make_item(40, 20), kWheat = make_item(80, 100);
const uint8_t kOwnTemplate[16] = {9, 9, 9, 9, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3};

// ---- the services ----
constexpr KilnOwner kItems = 7, kMod = 21, kOther = 22;
uint8_t g_code[8192];
bool g_feature = true;
uint64_t g_step = 5;
int g_mid_calls = 0, g_mid_fail_at = -1;
bool g_item_reads_break = false;
std::map<uintptr_t, KilnMidFn> g_mid;
std::map<std::string, std::pair<uint32_t, std::string>> g_rows;
std::vector<std::string> g_log;
KilnHooksApi g_hooks{};
KilnCapsApi g_caps{};
KilnApi g_api_table{};

const std::vector<std::string_view> kSymbols = {
    "gather/PlantGive", "gather/NodeDrops", "gather/NodePut", "gather/NodeItemAmount", "gather/NodeTemplateParts", "gather/NodeSpawned",
    "gather/NodeBagGive", "gather/NodeNext", "gather/DigGive", "gather/BreakableCall", "gather/BreakableLoot", "gather/BreakableSpawned",
    "gather/BreakableDone", "gather/PieceLoot", "gather/PieceNext", "gather/LootSpawned", "gather/RegrowGive", "gather/RegrowNext"};
uintptr_t at(std::string_view name) {
    if (name == "gather/PieceNext") return at("gather/PieceLoot") + 5;
    for (size_t i = 0; i < kSymbols.size(); ++i)
        if (kSymbols[i] == name) return reinterpret_cast<uintptr_t>(g_code) + 64 * (i + 1);
    return 0;
}
const std::map<std::string_view, int64_t> kConstants = {
    {"gather/plant.tx", 0x220}, {"gather/plant.host_sp", 0x60}, {"gather/hit.source", 0xac}, {"gather/hit.root", 0x98},
    {"gather/hit.target", 0x9c}, {"gather/node.source_bp", 0x90}, {"gather/node.state_bp", 0x350}, {"gather/node.rng_sp", 0x68},
    {"gather/node.transform_bp", 0x80}, {"gather/node.count", 0xb0}, {"gather/node.parts", 0xe0}, {"gather/node.target_sp", 0x78},
    {"gather/node.height_min", 0x24}, {"gather/node.height_max", 0x28}, {"gather/node.speed_min", 0x34}, {"gather/node.speed_max", 0x38},
    {"gather/node.bag_tx", 0x360}, {"gather/dig.count_sp", 0x78}, {"gather/dig.list_sp", 0x70}, {"gather/dig.cap_bp", 0x80},
    {"gather/breakable.item_sp", 0x50}, {"gather/breakable.amount_sp", 0x54}, {"gather/breakable.level_sp", 0x58},
    {"gather/breakable.rng_bp", 0x58}, {"gather/piece.event_at", 0x10}, {"gather/piece.event_bp", 0xe8},
    {"spawn/record.template", 0x28}, {"storage.kind", 0x18}};

void setup_services() {
    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.mid = [](KilnOwner, uintptr_t target, int32_t, KilnMidFn fn, void*, KilnHandle* out) -> KilnResult {
        if (g_mid_calls++ == g_mid_fail_at) return KILN_ERR_INTERNAL;
        g_mid[target] = fn;
        *out = static_cast<KilnHandle>(g_mid_calls);
        return KILN_OK;
    };
    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) -> KilnResult {
        g_rows[std::string(name.ptr, name.len)] = {state, std::string(text.ptr, text.len)};
        return KILN_OK;
    };
    g_api_table.size = sizeof g_api_table;
    g_api_table.feature = [](KilnStr) -> bool { return g_feature; };
    g_api_table.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        *out = at(std::string_view(name.ptr, name.len));
        return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_api_table.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto it = kConstants.find(std::string_view(name.ptr, name.len));
        if (it == kConstants.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_api_table.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        return n == KILN_HOOKS_SERVICE ? static_cast<const void*>(&g_hooks) : n == KILN_CAPS_SERVICE ? &g_caps : nullptr;
    };
}

// ---- the world ----
struct World {
    alignas(16) uint8_t storage[64] = {};  // +0x18: which world
    void* job[2] = {};
    void* context[4] = {};                 // [0] = the job
    std::map<uint32_t, const uint8_t*> templates;
    std::map<std::pair<uint32_t, uint32_t>, std::vector<uint8_t>> parts;
    std::map<uint32_t, bool> grows;
    std::map<uint32_t, std::vector<uint8_t>> records;
    uint32_t self = 0;
    World() { context[0] = job; }
    void client(bool on) { storage[0x18] = on; }
    void part(uint32_t hash, uint32_t e, uint32_t word) {
        parts[{hash, e}].assign(8, 0);
        std::memcpy(parts[{hash, e}].data(), &word, 4);
    }
} W;

struct Given {
    uint32_t item, amount, entity;
    bool template_kept;
};
std::vector<Given> g_ground;   // loose items
std::vector<Given> g_bag;      // stacks added
uint32_t g_next_entity = 5000;
int g_commands = 0;
size_t g_room = 1000;          // stacks a plant's own inventory takes

void hook(std::string_view name, KilnRegisters* r) {
    const uintptr_t a = at(name);
    r->rip = a;
    const auto it = g_mid.find(a);
    if (it != g_mid.end()) it->second(r, nullptr);
}

struct Fakes {
    std::vector<kiln::gate::functions::ScopedFake> all;
    Fakes() {
        namespace f = kiln::gate::functions;
        all.push_back(f::items::jobStorage::set_fake([](void*) -> void* { return W.storage; }));
        all.push_back(f::world::entityRecord::set_fake([](void*, uint32_t e) -> void* {
            const auto t = W.templates.find(e);
            if (t == W.templates.end()) return nullptr;
            auto& r = W.records[e];
            r.assign(0x40, 0);
            std::memcpy(r.data() + 0x28, &t->second, 8);
            return r.data();
        }));
        all.push_back(f::world::getComponent::set_fake([](void* out, void*, uint32_t hash, uint32_t e) -> void* {
            const auto p = W.parts.find({hash, e});
            void* data = p == W.parts.end() ? nullptr : p->second.data();
            const uint64_t size = p == W.parts.end() ? 0 : p->second.size();
            std::memcpy(out, &data, 8);
            std::memcpy(static_cast<uint8_t*>(out) + 8, &size, 8);
            return out;
        }));
        all.push_back(f::world::getTemplateComponent::set_fake([](void*, uint32_t, uint32_t e) -> void* { return W.grows.count(e) ? &W : nullptr; }));
        all.push_back(f::world::currentEntityId::set_fake([](void*, void* out) -> void* {
            std::memcpy(out, &W.self, 4);
            return out;
        }));
        all.push_back(f::world::jobCommandBuffer::set_fake([](void*) -> void* { return &g_commands; }));
        all.push_back(f::items::spawnRandomLoot::set_fake([](void* args, void* item, uint32_t) {
            uint32_t it, source, made = g_next_entity++;
            std::memcpy(&it, item, 4);
            const uint8_t amount = static_cast<uint8_t*>(item)[4];  // the game reads one byte
            std::memcpy(&source, static_cast<uint8_t*>(args) + 0x50, 4);
            g_ground.push_back({it, amount, made, false});
            KilnRegisters r{};
            r.rsi = reinterpret_cast<uintptr_t>(args);
            r.rax = reinterpret_cast<uintptr_t>(&made);
            hook("gather/LootSpawned", &r);
        }));
        all.push_back(f::items::inventoryAddItems::set_fake(
            [](void* out, void*, uint32_t e, uint64_t, uint32_t item, uint32_t count, void*, void*, void*) -> void* {
                if (g_bag.size() < g_room) g_bag.push_back({item, count, e, false});
                else std::memcpy(static_cast<uint8_t*>(out) + 8, &count, 4);  // full: no error, the rest at 8
                return out;
            }));
    }
};

// ---- the listener under test ----
struct Seen {
    int calls = 0;
    KilnGatherReward head{};
    std::vector<KilnGatherLine> lines;
} g_seen;
using Edit = std::vector<KilnGatherLine> (*)(std::vector<KilnGatherLine>);
Edit g_edit = nullptr;
void KILN_CALL listener(KilnGatherReward* r, void*) {
    ++g_seen.calls;
    g_seen.head = *r;
    g_seen.lines.assign(r->lines, r->lines + r->count);
    if (!g_edit) return;
    const auto l = g_edit(g_seen.lines);
    if (r->set(r, l.data(), static_cast<uint32_t>(l.size())) != KILN_OK) check(false, "set() took the lines");
}
KilnGatherLine amount(KilnGatherLine l, uint32_t n) { return l.change = KILN_GATHER_AMOUNT, l.amount = n, l; }
KilnGatherLine added(const Item& i, uint32_t n) {
    KilnGatherLine l{};
    l.change = KILN_GATHER_ITEM, l.item = i.id, l.amount = n, l.origin = -1;
    return l;
}
std::vector<KilnGatherLine> twice(std::vector<KilnGatherLine> l) {
    for (auto& x : l)
        if (x.item) x = amount(x, x.amount * 2);
    return l;
}
std::vector<KilnGatherLine> with_resin(std::vector<KilnGatherLine> l) { return l.push_back(added(kResin, 3)), l; }
std::vector<KilnGatherLine> nothing(std::vector<KilnGatherLine>) { return {}; }
std::vector<KilnGatherLine> mountain(std::vector<KilnGatherLine> l) { return {amount(l[0], 5000)}; }
std::vector<KilnGatherLine> other_item(std::vector<KilnGatherLine> l) {
    KilnGatherLine x = added(kResin, 7);
    x.origin = l[0].origin;
    return {x};
}

KilnHandle g_h = 0;
void listen(Edit e) {
    g_seen = {};
    g_edit = e;
    g_ground.clear();
    g_bag.clear();
    if (!g_h && kGatherTable.listen(kMod, 0, &listener, nullptr, &g_h) != KILN_OK) check(false, "listen");
}
void quiet() {
    if (g_h) kGatherTable.unlisten(g_h);
    g_h = 0;
    g_seen = {};
    g_ground.clear();
    g_bag.clear();
}
uint64_t sum(const std::vector<Given>& v, const Item& i) {
    uint64_t n = 0;
    for (const auto& g : v)
        if (g.item == i.id) n += g.amount;
    return n;
}

struct Frame {
    alignas(64) uint8_t low[0x400] = {};
    alignas(64) uint8_t high[0x800] = {};
    KilnRegisters regs{};
    Frame() {
        regs.rsp = reinterpret_cast<uintptr_t>(low);
        regs.rbp = reinterpret_cast<uintptr_t>(high) + 0x200;
    }
    template <typename T>
    void sp(int64_t o, T v) { std::memcpy(reinterpret_cast<void*>(regs.rsp + static_cast<uintptr_t>(o)), &v, sizeof v); }
    template <typename T>
    void bp(int64_t o, T v) { std::memcpy(reinterpret_cast<void*>(regs.rbp + static_cast<uintptr_t>(o)), &v, sizeof v); }
    template <typename T>
    T from_sp(int64_t o) const { return rd<T>(regs.rsp + static_cast<uintptr_t>(o)); }
    template <typename T>
    T from_bp(int64_t o) const { return rd<T>(regs.rbp + static_cast<uintptr_t>(o)); }
};
struct Transform {
    int64_t p[3] = {int64_t{10} << 32, int64_t{20} << 32, (int64_t{-30} * (int64_t{1} << 32)) + (int64_t{1} << 31)};
    uint8_t rest[0x20] = {};
};
static_assert(sizeof(Transform) == 0x38);

// ---- a plant ----
struct Plant : Frame {
    alignas(8) uint8_t stacks[2 * 0x28] = {};
    uint32_t player = 3, host = 600;
    uint32_t* host_at = &host;
    Plant() {
        const uint32_t a[2] = {kWheat.id, 4}, b[2] = {kResin.id, 1};
        std::memcpy(stacks + 0x10, &a[0], 4), std::memcpy(stacks + 0x18, &a[1], 4);
        std::memcpy(stacks + 0x28 + 0x10, &b[0], 4), std::memcpy(stacks + 0x28 + 0x18, &b[1], 4);
        stacks[0x20] = 0xAB;  // a word of the game's own
        regs.rdi = reinterpret_cast<uintptr_t>(stacks);
        regs.r14 = regs.rdi + sizeof stacks;
        regs.r12 = reinterpret_cast<uintptr_t>(W.context);
        regs.r15 = reinterpret_cast<uintptr_t>(&player);
        sp(0x60, host_at);
    }
    void take() {
        hook("gather/PlantGive", &regs);
        for (uintptr_t p = regs.rdi; p != regs.r14; p += 0x28) g_bag.push_back({rd<uint32_t>(p + 0x10), rd<uint32_t>(p + 0x18), host, rd<uint8_t>(p + 0x20) == 0xAB});
    }
};

// ---- a blow: the game's loop, picking by itself where Kiln leaves it alone ----
struct Entry {
    uint8_t own[16];
    uint8_t item[16];
    uint8_t amount, pad[3];
    float weight;
};
static_assert(sizeof(Entry) == 0x28);
struct Blow : Frame {
    struct {
        int32_t rel;
        uint32_t n;
        uint8_t gap[8];
        Entry e[3];
    } drops{};
    alignas(8) uint8_t node[0x40] = {};
    uint32_t hit[2] = {};  // root, target: 4 bytes apart in the hit event
    uint32_t source = 3, seed = 1;
    uint8_t state[4] = {0, 0, 40, 0};
    Transform where;
    std::vector<uint64_t> scatter;
    Blow(uint32_t picks, bool world) {
        drops.rel = 16;
        drops.n = 2;
        std::memcpy(drops.e[0].item, kLog.guid, 16), drops.e[0].amount = 6, drops.e[0].weight = 3;
        std::memcpy(drops.e[1].own, kOwnTemplate, 16), drops.e[1].weight = 1;
        node[0x20] = world;
        hit[0] = 900;  // root
        hit[1] = 800;  // target
        regs.r15 = reinterpret_cast<uintptr_t>(&drops);
        regs.r14 = reinterpret_cast<uintptr_t>(node);
        regs.r12 = reinterpret_cast<uintptr_t>(W.context);
        sp(0x78, &hit[1]);
        sp(0x68, uint32_t{77}), sp(0x6c, uint32_t{4242});
        bp(-0x70, &source), bp(0x350, &state[0]), bp(-0x80, &where), bp(0xb0, uint64_t{picks});
    }
    uint64_t rng() const { return from_sp<uint64_t>(0x68); }
    void strike() {
        for (regs.r13 = 0; regs.r13 < from_bp<uint64_t>(0xb0); ++regs.r13) {
            hook("gather/NodeDrops", &regs);
            if (regs.rip == at("gather/NodeNext")) continue;
            if (regs.rip != at("gather/NodePut")) {
                Random r{from_sp<uint32_t>(0x68), from_sp<uint32_t>(0x6c)};
                const int32_t k = pick(drops.n, &r, [&](uint32_t j) { return drops.e[j].weight; });
                sp(0x68, r.a), sp(0x6c, r.b);
                if (k < 0) continue;
                regs.rdi = reinterpret_cast<uintptr_t>(&drops.e[k]);
            } else if (regs.rsi != reinterpret_cast<uintptr_t>(&where)) {
                check(false, "the way on needs the place in rsi");
            }
            put();
        }
    }
    void put() {
        Entry e;
        std::memcpy(&e, reinterpret_cast<const void*>(regs.rdi), sizeof e);
        uint32_t id = 0x811c9dc5u;
        for (uint8_t b : e.item) id = (id ^ b) * 0x01000193u;
        if (!node[0x20]) {
            regs.rdi = e.amount, regs.rbx = id;
            hook("gather/NodeBagGive", &regs);
            g_bag.push_back({static_cast<uint32_t>(regs.rbx), static_cast<uint32_t>(regs.rdi), hit[1], false});
            return;
        }
        // NodePut interleaves each pick with two disk draws, height, yaw and speed.
        scatter.push_back(rng());
        Random r{from_sp<uint32_t>(0x68), from_sp<uint32_t>(0x6c)};
        const auto field = [&](int n) { return rd<float>(regs.r14 + n); };
        random_between(&r, 0, 1);
        random_between(&r, 0, 1);
        random_between(&r, field(0x24), field(0x28));
        random_between(&r, -3, 3);
        random_between(&r, field(0x34), field(0x38));
        sp(0x68, r.a), sp(0x6c, r.b);
        const uint32_t made = g_next_entity++;
        if (rd<uint64_t>(reinterpret_cast<uintptr_t>(e.own))) {
            alignas(8) uint8_t parts[3 * 24];
            std::memset(parts, 0x11, sizeof parts);
            bp(0xe0, &parts[0]), bp(0xe8, uint64_t{3});
            hook("gather/NodeTemplateParts", &regs);
            Given g{0, 0, made, true};
            if (from_bp<uint64_t>(0xe8) == 4) {
                const auto more = from_bp<uintptr_t>(0xe0);
                check(std::memcmp(reinterpret_cast<const void*>(more), parts, sizeof parts) == 0 && rd<uint32_t>(more + 72) == 0xc6bfba33u &&
                          rd<uint64_t>(more + 88) == 8,
                      "the game's three parts and the loose item's own word");
                const auto w = rd<uintptr_t>(more + 80);
                g.item = rd<uint32_t>(w), g.amount = rd<uint16_t>(w + 6);
                check(rd<uint8_t>(w + 4) == 19 && rd<uint8_t>(w + 5) == 3, "an amount override preserves template level and rarity");
            }
            g_ground.push_back(g);
        } else {
            regs.rcx = e.amount;
            hook("gather/NodeItemAmount", &regs);
            g_ground.push_back({id, static_cast<uint16_t>(regs.rcx), made, false});
        }
        regs.rbx = made;
        hook("gather/NodeSpawned", &regs);
    }
};

void lazy() {
    std::printf("-- nothing until somebody asks\n");
    KilnGatherStatus s{};
    s.size = sizeof s;
    check(kGatherTable.listen(kMod, 0, &listener, nullptr, &g_h) == KILN_ERR_UNAVAILABLE && g_mid_calls == 0, "before Kiln is ready: unavailable");
    g_feature = false;
    gather_ready();
    kGatherTable.status(&s);
    check(!s.available && s.reason[0] && g_rows[kFeature].first == KILN_CAP_UNAVAILABLE && !g_marks_work, "a build without the places: off, with a reason");
    g_feature = true;
    gather_ready();
    kGatherTable.status(&s);
    check(s.available && !s.hooked && !s.reason[0] && g_rows[kFeature].first == KILN_CAP_AVAILABLE && g_mid_calls == 0, "ready: available, and no hook");
    check(kGatherTable.listen(kMod, 0, nullptr, nullptr, &g_h) == KILN_ERR_INVALID_ARGUMENT, "no function, no listener");
    listen(nullptr);
    kGatherTable.status(&s);
    check(g_mid_calls == 13 && s.hooked && s.listeners == 1, "the first listener puts the thirteen hooks in");
    check(g_rows[kFeature].second.find("hooks in") != std::string::npos, "and the row says so");
    quiet();
    Plant p;
    const KilnRegisters was = p.regs;
    p.take();
    check(g_seen.calls == 0 && p.regs.rdi == was.rdi && p.regs.r14 == was.r14 && g_bag.size() == 2, "without a listener the hooks touch nothing");
    listen(nullptr);
    quiet();
    check(g_mid_calls == 13, "a second listener puts nothing in again");
}

void plants() {
    std::printf("-- a plant\n");
    W.templates[600] = kWheat.guid;
    listen(nullptr);
    {
        Plant p;
        const uintptr_t first = p.regs.rdi;
        p.take();
        check(g_seen.calls == 1 && g_seen.lines.size() == 2 && g_seen.lines[0].item == kWheat.id && g_seen.lines[0].amount == 4, "the lines, after the game's bonuses");
        check(g_seen.head.source == KILN_GATHER_PLANT && g_seen.head.causer == 3 && g_seen.head.entity == 600 &&
                  std::memcmp(g_seen.head.template_guid, kWheat.guid, 16) == 0, "who and what");
        check(g_seen.head.has_position && g_seen.head.position[0] == 600, "where");
        check((g_seen.head.flags & (KILN_GATHER_LAST | KILN_GATHER_TO_BAG)) == (KILN_GATHER_LAST | KILN_GATHER_TO_BAG) &&
                  (g_seen.head.flags & KILN_GATHER_PLANTED_KNOWN) && !(g_seen.head.flags & KILN_GATHER_PLANTED), "a wild one: not planted");
        check(p.regs.rdi == first && g_bag.size() == 2, "nobody changed it: the game's own list goes on");
    }
    W.part(fnv("keen::ecs::DespawnLink"), 600, 590);
    W.part(fnv("keen::ecs::DynamicUpgrade"), 590, 600);
    W.grows[590] = true;
    listen(&twice);
    {
        Plant p;
        std::vector<uint8_t> was(p.stacks, p.stacks + sizeof p.stacks);
        p.take();
        check(g_seen.head.flags & KILN_GATHER_PLANTED, "on a growth root that names it: planted");
        check(g_bag.size() == 2 && g_bag[0].amount == 8 && g_bag[1].amount == 2 && g_bag[0].template_kept, "twice as much, the stacks' other words kept");
        check(std::memcmp(was.data(), p.stacks, was.size()) == 0, "the game's own list is left as it was");
    }
    listen(&with_resin);
    Plant().take();
    check(sum(g_bag, kWheat) == 4 && sum(g_bag, kResin) == 4, "one more line");
    listen(&nothing);
    {
        Plant p;
        p.take();
        check(g_bag.empty() && p.regs.rdi == p.regs.r14 && p.regs.rdi, "nothing at all");
    }
    listen(&mountain);
    Plant().take();
    check(g_bag.size() == 50 && sum(g_bag, kWheat) == 5000 && g_bag[49].amount == 100, "five thousand: fifty stacks, none broken");
    listen(&twice);
    W.client(true);
    Plant().take();
    check(g_seen.calls == 0 && sum(g_bag, kWheat) == 4, "a hosting player's own copy of the world: left alone");
    W.client(false);
    quiet();
}

void blows() {
    std::printf("-- a blow\n");
    W.templates[800] = kOwnTemplate;
    constexpr uint32_t picks = 24;
    Blow plain(picks, true);
    plain.strike();
    const auto game = g_ground;
    listen(nullptr);
    {
        Blow b(picks, true);
        b.strike();
        bool same = g_ground.size() == game.size() && b.rng() == plain.rng() && b.scatter == plain.scatter;
        for (size_t i = 0; same && i < game.size(); ++i)
            same = g_ground[i].item == game[i].item && g_ground[i].amount == game[i].amount && g_ground[i].template_kept == game[i].template_kept;
        check(same && !game.empty(), "a listener that changes nothing: the same picks, the same random numbers after");
        check(!t_blow.ours, "a read-only handler leaves the original drop loop in charge");
        check(g_seen.calls == 1 && g_seen.lines.size() == game.size(), "one reward for a blow, with every pick");
        check(g_seen.head.source == KILN_GATHER_NODE && g_seen.head.causer == 3 && g_seen.head.root == 900 && g_seen.head.entity == 800, "who and what");
        check(g_seen.head.has_position && g_seen.head.position[0] == 10 && g_seen.head.position[2] == -29.5, "where");
        check((g_seen.head.flags & KILN_GATHER_LAST) == 0, "not used up yet");
    }
    for (int mask = 0; mask < 4; ++mask) {
        quiet();
        Blow original(24, true), edited(24, true);
        for (auto* b : {&original, &edited}) {
            if (mask & 1) wr<float>(b->regs.r14 + 0x28, 1.0f);
            if (mask & 2) wr<float>(b->regs.r14 + 0x38, 2.0f);
        }
        original.strike();
        const auto expected = g_ground;
        listen(&twice);
        edited.strike();
        bool exact = g_seen.lines.size() == expected.size() && expected.size() == g_ground.size();
        for (size_t i = 0; exact && i < expected.size(); ++i)
            exact = g_seen.lines[i].item == expected[i].item && g_ground[i].amount == 2 * expected[i].amount &&
                    g_ground[i].template_kept == expected[i].template_kept;
        check(exact && original.scatter == edited.scatter && original.rng() == edited.rng(),
              "the handler sees the actual weighted picks including scatter, and changing amounts preserves scatter");
    }
    size_t own = 0;
    for (const auto& g : game) own += g.template_kept;
    listen([](std::vector<KilnGatherLine> l) {
        for (auto& x : l) {
            if (!x.item) {
                x.item = kResin.id;
                x.pickup_level = 19;
                x.pickup_rarity = 3;
                x = amount(x, 2);
            }
            else x = amount(x, x.amount * 3);
        }
        return l;
    });
    {
        Blow b(picks, true);
        b.state[2] = 0;
        b.strike();
        check(sum(g_ground, kLog) == (game.size() - own) * 18 && sum(g_ground, kResin) == own * 2 && own > 0 && own < game.size(),
              "other amounts, for items and for drops with a template of their own");
        check(g_seen.head.flags & KILN_GATHER_LAST, "this one used it up");
    }
    listen(&with_resin);
    Blow(picks, true).strike();
    check(g_ground.size() == game.size() + 1 && sum(g_ground, kResin) == 3, "a tree that gives resin besides");
    listen(&nothing);
    {
        Blow b(picks, true);
        b.strike();
        check(g_ground.empty() && b.rng() == plain.rng(), "nothing; the random numbers go on as in the game");
    }
    listen([](std::vector<KilnGatherLine> l) {
        for (auto& x : l)
            if (x.item) return std::vector<KilnGatherLine>{amount(x, 100000)};
        return l;
    });
    Blow(picks, true).strike();
    check(sum(g_ground, kLog) == 100000 && g_ground.size() <= kPieces, "a hundred thousand logs: more and bigger pieces, none lost");
    listen([](std::vector<KilnGatherLine>) { return std::vector<KilnGatherLine>{added(kResin, UINT32_MAX)}; });
    Blow(picks, true).strike();
    check(!t_blow.ours && g_ground.size() == game.size() && sum(g_ground, kLog) == sum(game, kLog),
          "a reward that would exhaust its own marks leaves the original blow intact");
    listen(&other_item);
    Blow(1, true).strike();
    check(g_ground.size() == 1 && sum(g_ground, kResin) == 7 && !g_ground[0].template_kept, "another item");
    W.client(true);
    listen(&nothing);
    Blow(picks, true).strike();
    check(g_seen.calls == 0 && g_ground.size() == game.size(), "another world: the game's");
    W.client(false);

    listen(&twice);
    {
        Blow b(1, false);
        std::memset(b.drops.e[1].own, 0, 16), b.drops.n = 1;
        b.strike();
        check(g_seen.head.flags & KILN_GATHER_TO_BAG && g_bag.size() == 1 && g_bag[0].amount == 12, "a node that gives into the bag: twice");
        listen([](std::vector<KilnGatherLine> l) { return std::vector<KilnGatherLine>{amount(l[0], 300)}; });
        Blow c(1, false);
        std::memset(c.drops.e[1].own, 0, 16), c.drops.n = 1;
        c.strike();
        check(g_bag.size() == 3 && sum(g_bag, kLog) == 300, "three stacks into the bag, wider than the entry's own byte");
    }

    // twenty trees in one blast: twenty rewards, each its own
    listen(&twice);
    uint64_t before = 0, after = 0;
    for (int i = 0; i < 20; ++i) {
        const auto keep = g_ground.size();
        Blow b(3, true);
        b.hit[1] = 2000 + static_cast<uint32_t>(i);
        b.sp(0x68, uint32_t{100} + static_cast<uint32_t>(i));
        b.strike();
        for (size_t k = keep; k < g_ground.size(); ++k)
            if (!g_ground[k].template_kept) after += g_ground[k].amount;
        for (const auto& l : g_seen.lines) before += l.item ? l.amount : 0;
    }
    check(g_seen.calls == 20 && after == before * 2 && before > 0, "twenty trees at once: twenty rewards, each doubled once");
    quiet();
}

void digging() {
    std::printf("-- dug ground\n");
    struct Dig : Frame {
        alignas(8) uint8_t list[12 * 0x18] = {};
        float where[3] = {1.5f, 2, 3};
        uint32_t tx[4] = {3, 0, 0, 0};
        explicit Dig(uint64_t room) {
            std::memcpy(list, kLog.guid, 16);
            const uint32_t n = 9;
            std::memcpy(list + 0x10, &kLog.id, 4), std::memcpy(list + 0x14, &n, 4);
            regs.r12 = reinterpret_cast<uintptr_t>(tx);
            regs.r13 = reinterpret_cast<uintptr_t>(where);
            sp(0x70, &list[0]), sp(0x78, uint64_t{1}), bp(-0x80, room);
        }
        void go() {
            hook("gather/DigGive", &regs);
            const auto l = from_sp<uintptr_t>(0x70);
            for (uint64_t i = 0; i < from_sp<uint64_t>(0x78); ++i)
                g_bag.push_back({rd<uint32_t>(l + i * 0x18 + 0x10), rd<uint32_t>(l + i * 0x18 + 0x14), 0, std::memcmp(reinterpret_cast<void*>(l + i * 0x18), kResin.guid, 16) == 0});
        }
    };
    listen(&with_resin);
    {
        Dig d(8);
        d.go();
        check(g_seen.head.source == KILN_GATHER_TERRAIN && g_seen.head.causer == 3 && !g_seen.head.entity && g_seen.head.position[0] == 1.5, "who and where; no entity");
        check(sum(g_bag, kLog) == 9 && sum(g_bag, kResin) == 3 && g_bag[1].template_kept, "one more, with the item's own GUID");
    }
    g_bag.clear();
    {
        Dig d(12);
        d.go();
        check(d.from_sp<uintptr_t>(0x70) == reinterpret_cast<uintptr_t>(d.list) && sum(g_bag, kResin) == 3, "a list on the heap keeps its address: the game frees it");
    }
    listen(&nothing);
    Dig(8).go();
    check(g_bag.empty(), "nothing");
    listen(&mountain);
    {
        Dig d(12);
        d.go();
        check(d.from_sp<uintptr_t>(0x70) == reinterpret_cast<uintptr_t>(d.list) &&
              d.from_sp<uint64_t>(0x78) == 1 && sum(g_bag, kLog) == 5000,
              "a heap dig keeps the full material count in one undo entry even above twelve stacks");
    }
    listen(&twice);
    {
        Dig d(8);
        d.sp(0x78, uint64_t{0});
        d.go();
        check(g_seen.calls == 0, "ground that gives nothing is no reward");
        W.client(true);
        Dig e(8);
        e.go();
        W.client(false);
        check(g_seen.calls == 0 && sum(g_bag, kLog) == 9, "another world: the game's");
    }
    quiet();
}

void broken_things() {
    std::printf("-- something broke\n");
    struct Barrel : Frame {
        uint32_t row[64] = {};
        Transform where;
        bool spawned = false;
        Barrel() {
            row[38] = 900, row[39] = 1300, row[43] = 3;  // hit.root 0x98, hit.target 0x9c, hit.source 0xac
            W.self = 1300;
            regs.rdi = reinterpret_cast<uintptr_t>(&row[39]);
            hook("gather/BreakableCall", &regs);
            regs.r15 = reinterpret_cast<uintptr_t>(W.context);
            regs.r12 = reinterpret_cast<uintptr_t>(&where);
            sp(0x50, kLog.id), sp(0x54, uint16_t{2}), sp(0x58, uint16_t{11});
        }
        void go() {
            hook("gather/BreakableLoot", &regs);
            if (regs.rip == at("gather/BreakableDone")) return;
            uint32_t made = g_next_entity++;
            g_ground.push_back({from_sp<uint32_t>(0x50), from_sp<uint16_t>(0x54), made, false});
            regs.rax = reinterpret_cast<uintptr_t>(&made);
            hook("gather/BreakableSpawned", &regs);
        }
    };
    listen(nullptr);
    Barrel().go();
    check(g_seen.head.source == KILN_GATHER_BREAKABLE && g_seen.head.causer == 3 && g_seen.head.root == 900 && g_seen.head.entity == 1300 &&
              g_seen.lines[0].level == 11 && g_seen.head.has_position, "who, what, where and the level the game rolled");
    check(g_ground.size() == 1 && g_ground[0].amount == 2, "unchanged: the game's own way");
    listen(&mountain);
    Barrel().go();
    check(sum(g_ground, kLog) == 5000 && g_ground.size() == 50, "five thousand: fifty loose stacks, each fits the game's one byte");
    listen(&nothing);
    Barrel().go();
    check(g_ground.empty(), "nothing");
    listen(&with_resin);
    {
        Barrel b;
        W.self = 1301;  // another one, that no blow broke
        b.go();
        check(g_seen.head.causer == 0 && g_seen.head.entity == 1301 && sum(g_ground, kLog) == 2 && sum(g_ground, kResin) == 3, "nobody broke it: no name; one more item");
        KilnRegisters r{};
        r.rdi = 12;
        hook("gather/BreakableCall", &r);
    }

    struct PieceArgs {
        uint8_t head[0x18] = {};
        Transform where;
        uint32_t entity = 1400, pad = 0;
    } args;
    static_assert(offsetof(PieceArgs, entity) == 0x50);
    uint32_t row[64] = {};
    row[38] = 901, row[39] = 1400, row[43] = 4;
    uint32_t item[2] = {kLog.id, 3};
    Frame f;
    f.regs.r15 = reinterpret_cast<uintptr_t>(W.context);
    f.regs.rcx = reinterpret_cast<uintptr_t>(&args), f.regs.rdx = reinterpret_cast<uintptr_t>(item), f.regs.r8 = 1;
    f.bp(0xe8, reinterpret_cast<uintptr_t>(row) + 0x10);
    listen(&twice);
    hook("gather/PieceLoot", &f.regs);
    check(f.regs.rip == at("gather/PieceNext") && sum(g_ground, kLog) == 6 && g_seen.head.causer == 4 && g_seen.head.entity == 1400, "a broken piece: six for three");
    listen(nullptr);
    hook("gather/PieceLoot", &f.regs);
    check(f.regs.rip == at("gather/PieceLoot") && g_ground.empty(), "unchanged: the game's own call follows");
    quiet();
}

void regrowth() {
    std::printf("-- fruit that grew back\n");
    struct Bush : Frame {
        Bush() {
            regs.r13 = reinterpret_cast<uintptr_t>(W.context);
            regs.r8 = 600, regs.r9 = 77;
            sp(0x20, kWheat.id), sp(0x28, uint32_t{2});
        }
        void go() {
            hook("gather/RegrowGive", &regs);
            if (regs.rip != at("gather/RegrowNext") && g_bag.size() < g_room)
                g_bag.push_back({from_sp<uint32_t>(0x20), from_sp<uint32_t>(0x28), 600, true});
        }
    };
    listen(&twice);
    Bush().go();
    check(g_seen.head.source == KILN_GATHER_REGROWTH && !g_seen.head.causer && g_seen.head.entity == 600 && sum(g_bag, kWheat) == 4 && g_bag.size() == 1, "nobody did it; twice as much");
    listen(&with_resin);
    Bush().go();
    check(sum(g_bag, kWheat) == 2 && sum(g_bag, kResin) == 3, "one more kind of fruit");
    listen(&with_resin);
    g_room = 1;
    Bush().go();
    g_room = 1000;
    check(sum(g_bag, kWheat) == 2 && !sum(g_bag, kResin), "room for one stack: the plant's own fruit takes it, not what a mod adds");
    listen(&nothing);
    Bush().go();
    check(g_bag.empty(), "nothing");
    quiet();
}

void who_listens() {
    std::printf("-- mods that go, throw or call back\n");
    listen(&twice);
    KilnHandle second = 0;
    kGatherTable.listen(kOther, 1, [](KilnGatherReward* r, void*) {
        r->set(r, nullptr, 0);
        throw 1;
    }, nullptr, &second);
    Plant().take();
    KilnGatherStatus s{};
    s.size = sizeof s;
    kGatherTable.status(&s);
    check(sum(g_bag, kWheat) == 8 && s.faults == 1 && s.available, "one that breaks takes nothing away; the other's change goes out");
    gather_cancel_owner(kOther);
    Plant().take();
    kGatherTable.status(&s);
    check(s.listeners == 1 && s.faults == 1, "a mod that is gone is not called");
    kiln::retire::mark(kOther);
    check(kGatherTable.listen(kOther, 0, &listener, nullptr, &second) == KILN_ERR_REVOKED, "and cannot come back");
    KilnHandle inner = 0;
    static int nested;
    nested = 0;
    kGatherTable.listen(kMod, 5, [](KilnGatherReward*, void*) {
        if (nested++) return;
        Plant other;
        wr<uint32_t>(other.regs.rdi + 0x10, kLog.id);
        other.take();
    }, nullptr, &inner);
    g_seen.calls = 0;
    g_bag.clear();  // count only the nested pair below
    Plant().take();
    check(g_seen.calls == 1 && nested == 1, "a reward a handler causes itself is not asked about again");
    check(sum(g_bag, kWheat) == 8 && sum(g_bag, kLog) == 4, "a nested plant does not overwrite the outer handler's reward");
    kGatherTable.unlisten(inner);
    quiet();
}

void faults_apart() {
    std::printf("-- a mod's faults are not the game's\n");
    listen(&twice);
    KilnHandle bad = 0;
    kGatherTable.listen(kMod, 1, [](KilnGatherReward*, void*) { throw 1; }, nullptr, &bad);
    for (uint32_t i = 0; i < 2 * kMaxFaults; ++i) Plant().take();
    kGatherTable.unlisten(bad);
    g_bag.clear();
    g_item_reads_break = true;
    Plant().take();
    g_item_reads_break = false;
    KilnGatherStatus s{};
    s.size = sizeof s;
    kGatherTable.status(&s);
    check(sum(g_bag, kWheat) == 4, "a read that faults: the game's own reward goes out");
    check(s.available && s.faults >= 2 * kMaxFaults + 1, "a listener's many faults and one of a read: counted together, and still on");
    g_bag.clear();
    Plant().take();
    check(sum(g_bag, kWheat) == 8, "the next reward is changed again");
    quiet();
}

void the_marks() {
    std::printf("-- the marks for the received rows\n");
    check(g_want.load() != nullptr && g_marks_work, "the received rows can have them");
    g_marking = true;
    ground().clear();
    Plant p;
    p.take();
    const auto tx = [&](Frame& f, int64_t o) { return reinterpret_cast<const void*>(f.regs.rbp + static_cast<uintptr_t>(o)); };
    const Mark a = take_tx(tx(p, 0x220), 600, g_step);
    check(a.reward && a.source == KILN_GATHER_PLANT, "a plant's transaction, without any listener");
    p.take();
    gather_world_stop();
    check(!take_tx(tx(p, 0x220), 600, g_step).reward, "a reused transaction, source and step after world stop have no mark");
    g_ground.clear();
    Blow b(5, true);
    b.strike();
    bool all = !g_ground.empty();
    uint64_t id = 0;
    for (const auto& g : g_ground) {
        const Mark m = ground().find(g.entity);
        all = all && m.reward && m.ground && m.source == KILN_GATHER_NODE && (!id || id == m.reward);
        id = m.reward;
    }
    check(all && id != a.reward, "every loose piece of one blow has the blow's number");
    listen(&with_resin);
    Blow(5, true).strike();
    all = true;
    for (const auto& g : g_ground) all = all && ground().find(g.entity).reward == g_seen.head.id;
    check(all, "the listener saw the same number, and an added item has it too");
    ground().clear();
    W.client(true);
    g_ground.clear();
    Blow(5, true).strike();
    check(ground().size() == 0, "another world leaves no marks");
    W.client(false);
    g_marking = false;
    quiet();
    Blow(5, true).strike();
    check(ground().size() == 0, "nobody reads them: none are kept");
}

void a_hook_that_fails() {
    std::printf("-- a hook that cannot be placed\n");
    g_hooked = false;
    g_mid_calls = 0;
    g_mid_fail_at = 6;
    KilnHandle h = 0;
    check(kGatherTable.listen(kMod, 0, &listener, nullptr, &h) == KILN_ERR_UNAVAILABLE && !h, "no listener");
    KilnGatherStatus s{};
    s.size = sizeof s;
    kGatherTable.status(&s);
    check(!s.available && std::string(s.reason).find("could not be placed") != std::string::npos && g_rows[kFeature].first == KILN_CAP_UNAVAILABLE && !g_marks_work,
          "off, and the row says why");
    Plant p;
    p.take();
    Blow(5, true).strike();
    check(g_bag.size() == 2 && !g_ground.empty(), "the game goes on by itself");

    // No memory near the exe: a 14-byte jump would be needed, and its first place already holds a jump. The hook layer refuses
    // that one before it writes a byte (gather_hook_test.cpp has the real one do it), so nothing is in and nothing is written.
    g_off = false;
    g_mid_calls = g_mid_fail_at = 0;
    g_mid.clear();
    gather_ready();
    const auto rc = kGatherTable.listen(kMod, 0, &listener, nullptr, &h);
    kGatherTable.status(&s);
    check(rc == KILN_ERR_UNAVAILABLE && !h && g_mid.empty() && !s.available && !g_marks_work &&
              std::string(s.reason).find("gather/PlantGive") != std::string::npos,
          "the first place refused: off, its name in the reason, and no hook in at all");
}
}  // namespace

namespace kitems {
void items_log(int, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_log.emplace_back(b);
}
const KilnApi* items_api() { return &g_api_table; }
KilnOwner items_owner() { return kItems; }
KilnResult items_item_info(uint32_t id, KilnItemInfo* out) {
    if (g_item_reads_break) throw 1;  // the host's __try is a try (gather_runtime_test.sh)
    for (const Item* i : {&kLog, &kResin, &kWheat})
        if (i->id == id) {
            out->id = id;
            std::memcpy(out->guid, i->guid, 16);
            out->max_stack = i->stack;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}
uint64_t current_step() { return g_step; }
bool items_tx_in_server_world(void*) { return W.storage[0x18] == 0; }
uint32_t items_tx_operator(const void* tx) { return *static_cast<const uint32_t*>(tx); }
uintptr_t items_world_of(const void*) { return reinterpret_cast<uintptr_t>(&W); }
bool items_entity_position(uintptr_t, uint32_t e, double out[3]) { return out[0] = e, out[1] = 2, out[2] = 3, true; }
void fishing_mark() {}
}  // namespace kitems

int main() {
    setup_services();
    gf_test_shim::reset();
    Fakes fakes;
    lazy();
    plants();
    blows();
    digging();
    broken_things();
    regrowth();
    who_listens();
    faults_apart();
    the_marks();
    a_hook_that_fails();
    std::printf("%d failure(s)\n", failures);
    return failures ? 1 : 0;
}
