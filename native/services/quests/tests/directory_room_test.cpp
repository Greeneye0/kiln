// SPDX-License-Identifier: MIT
// The journal's NPC lists on the host: directory_room.cpp itself, hooked into a model of the game's two users of its list
// of 64 NPC pointers, built from the disassembly of client 27410447 (enshrouded.exe 189a2b13; docs/re/npc-roster.md "The
// journal's lists"). No game memory, no Wine. The gate functions API is a fake that keeps the one subscription.
//
// The model, function by function (RVAs on 27410447):
//  - NPC Directory page 0xc54070: a list on its stack (data = inline room, count 0, capacity 64, grow callback 0xb357c0,
//    allocator 0). For each roster NPC that is unlocked and has a summon tool (itemId +0x24) and belongs to the open tab
//    (0 crafters: workshop +0x1c set, not assistant +8; 1 assistants: workshop and assistant; 2 villagers: no workshop),
//    a push. Placed or not makes no difference. The page ends with ChangeCapacity(list, 0).
//  - Document browser 0xc82350: the same list type and callback, the crafters with a summon tool, unlocked or not; it
//    frees the buffer itself when the capacity is past 64 (`jmp [vtbl+0x10]`).
//  - Policy 0xb357c0: the capacity doubles from max(capacity, 1) until it holds the request, then ChangeCapacity.
//  - ChangeCapacity 0xd9c390 (8-byte entries, 64 inline; the policy and the page's release are its only callers): stays
//    inline up to 64; past it takes the list's allocator word (+0x20, bit 0 = may grow), allocates through `call
//    [vtbl+8]`, copies, frees the old buffer through `jmp [vtbl+0x10]` when that was not the inline room; no allocator:
//    "No allocator set in BaseDynamicArray" and the game stops.
#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

inline void Sleep(unsigned) {}  // the host's windows.h shim has none
#include "../directory_room.cpp"

static int g_failures = 0;
#define CHECK(c)                                                                     \
    do {                                                                             \
        if (!(c)) {                                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);                \
            ++g_failures;                                                            \
        }                                                                            \
    } while (0)

// ---- the fakes: Kiln's API, its log, the guarded copy and the gate functions
namespace {

uint32_t g_side = KILN_SIDE_CLIENT;
bool g_feature_on = true;
std::string g_missing_constant;
int64_t g_room8 = 64;
std::vector<std::string> g_asked;  // the feature and constant names the service asked for
std::vector<std::pair<int, std::string>> g_log;
bool g_refuse_subscribe = false;
struct Sub {
    uint32_t func_id = 0, phase = 0, flags = 0;
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    int count = 0;
} g_sub;

const KilnApi kApi = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.side = []() -> uint32_t { return g_side; };
    a.feature = [](KilnStr name) -> bool {
        g_asked.emplace_back(name.ptr, name.len);
        return g_feature_on;
    };
    a.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        g_asked.push_back(n);
        if (n == g_missing_constant) return KILN_ERR_UNAVAILABLE;
        if (n == "quests/npcdirlist.cap") *out = 0x10;
        else if (n == "quests/npcdirlist.alloc") *out = 0x20;
        else if (n == "quests/npcdirlist.room") *out = 64;
        else if (n == "quests/npcdirlist.room8") *out = g_room8;
        else if (n == "quests/npcdirlist.buf") *out = 0x28;
        else if (n == "quests/npcdirlist.alloc_slot") *out = 8;
        else if (n == "quests/npcdirlist.free_slot") *out = 0x10;
        else return KILN_ERR_UNAVAILABLE;
        return KILN_OK;
    };
    return a;
}();

size_t logged(const char* part, int level = -1) {
    return static_cast<size_t>(std::count_if(g_log.begin(), g_log.end(), [&](const auto& l) {
        return l.second.find(part) != std::string::npos && (level < 0 || l.first == level);
    }));
}

}  // namespace

namespace kiln::knowledge {
const KilnApi* g_api = &kApi;
KilnOwner g_owner = 7;
void logf(int level, const char* fmt, ...) {
    char line[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(line, sizeof line, fmt, ap);
    va_end(ap);
    g_log.emplace_back(level, line);
}
bool copy_guarded(void* dst, const void* src, size_t n) {
    if (!src) return false;
    std::memcpy(dst, src, n);
    return true;
}
}  // namespace kiln::knowledge

namespace {

// ---- the game
constexpr size_t kRoom = 64;
struct Npc {
    uint32_t workshop = 0;  // +0x1c
    bool assistant = false;  // +8
    uint32_t item = 0;       // +0x24
    bool unlocked = true;    // the directory's entry
};
struct List {
    const Npc** data;
    uint64_t count;
    uint64_t cap;
    bool (*grow)(List*, int64_t, uint8_t);
    uint64_t alloc;
    const Npc* inline_buf[kRoom];
};
static_assert(offsetof(List, count) == 8 && offsetof(List, cap) == 0x10 && offsetof(List, grow) == 0x18 &&
                  offsetof(List, alloc) == 0x20 && offsetof(List, inline_buf) == 0x28,
              "the game's list header");

struct Fatal : std::runtime_error {
    using std::runtime_error::runtime_error;
};
struct Heap {
    uint64_t allocated = 0, released = 0;
} g_heap;  // what the game asked the list's allocator for

// the engine helpers 0x88d1a0 and 0x8a2f00: through the object's vtable, at the build's slots
void* game_allocate(uint64_t word, size_t size) {
    auto* obj = reinterpret_cast<kiln::summonroom::Allocator*>(word & ~uint64_t{1});
    auto* vt = *reinterpret_cast<void* const* const*>(obj);
    void* p = reinterpret_cast<kiln::summonroom::AllocateFn>(const_cast<void*>(vt[1]))(obj, size, 0x10, 0, 0);
    if (!p) throw Fatal("out of memory");
    ++g_heap.allocated;
    return p;
}
void game_release(uint64_t word, void* p) {
    auto* obj = reinterpret_cast<kiln::summonroom::Allocator*>(word & ~uint64_t{1});
    if (!obj) throw Fatal("free through a null allocator");
    auto* vt = *reinterpret_cast<void* const* const*>(obj);
    reinterpret_cast<kiln::summonroom::ReleaseFn>(const_cast<void*>(vt[2]))(obj, p, 0);
    ++g_heap.released;
}

void run_hook(List* L, uint64_t new_cap, uint8_t can_fail) {
    if (!g_sub.fn) return;  // the game as shipped
    uint64_t stack[1] = {};
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uint64_t>(L);
    frame.gpr[1] = new_cap;
    frame.gpr[2] = can_fail;
    frame.stack = stack;
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.func_id = g_sub.func_id;
    call.frame = &frame;
    g_sub.fn(&call, g_sub.user);
}

bool change_capacity(List* L, uint64_t new_cap, uint8_t can_fail) {
    run_hook(L, new_cap, can_fail);
    const uint64_t old_cap = L->cap;
    if (new_cap == old_cap) return true;
    uint64_t threshold = kRoom;
    if (old_cap != 0 && (L->alloc & 1) == 0) threshold = old_cap;
    const uint64_t keep = std::min<uint64_t>(new_cap, L->count);
    const Npc** old = L->data;
    if (old_cap <= kRoom && new_cap <= threshold) {
        L->count = keep;
        L->cap = new_cap;
        L->data = new_cap ? L->inline_buf : nullptr;
        return true;
    }
    const Npc** fresh = nullptr;
    if (new_cap == 0) {
        fresh = nullptr;
    } else if (new_cap <= threshold) {
        fresh = L->inline_buf;
    } else {
        if ((L->alloc & ~uint64_t{1}) == 0 || (L->alloc & 1) == 0) {
            if (!can_fail) throw Fatal("No allocator set in BaseDynamicArray");
            return false;
        }
        fresh = static_cast<const Npc**>(game_allocate(L->alloc, new_cap * sizeof(Npc*)));
    }
    if (fresh && old && keep) std::memmove(fresh, old, keep * sizeof(Npc*));
    if (old && old_cap > kRoom) game_release(L->alloc, old);
    L->data = fresh;
    L->count = keep;
    L->cap = new_cap;
    return true;
}

bool policy(List* L, int64_t request, uint8_t can_fail) {
    if (request >= 0) return change_capacity(L, static_cast<uint64_t>(request), can_fail);
    const uint64_t need = static_cast<uint64_t>(-request);
    uint64_t cap = std::max<uint64_t>(L->cap, 1);
    while (cap < need) cap += cap;
    if (cap <= L->cap) return true;
    return change_capacity(L, cap, can_fail);
}

void push(List* L, const Npc* npc) {
    const uint64_t need = L->count + 1;
    if (need > L->cap && !L->grow(L, -static_cast<int64_t>(need), 0)) return;
    L->data[L->count++] = npc;
}

void init_list(List& L) {
    L.data = L.inline_buf;
    L.count = 0;
    L.cap = kRoom;
    L.grow = &policy;
    L.alloc = 0;
}

enum class Tab { Crafters, Assistants, Villagers };
bool on_tab(const Npc& n, Tab t) {
    if (t == Tab::Villagers) return n.workshop == 0;
    return n.workshop != 0 && n.assistant == (t == Tab::Assistants);
}

struct Result {
    bool fatal = false;
    std::string why;
    size_t listed = 0;
    bool contents_ok = false;
};

// one draw of the NPC Directory page (0xc54070) on one tab
Result draw_page(const std::vector<Npc>& roster, Tab tab) {
    Result r;
    List list;
    init_list(list);
    try {
        std::vector<const Npc*> want;
        for (const Npc& n : roster) {
            if (!n.unlocked || !n.item || !on_tab(n, tab)) continue;
            want.push_back(&n);
            push(&list, &n);
        }
        r.listed = list.count;
        r.contents_ok = list.count == want.size() && std::equal(want.begin(), want.end(), list.data);
        change_capacity(&list, 0, 0);
    } catch (const Fatal& e) {
        r.fatal = true;
        r.why = e.what();
    }
    return r;
}

// the document browser (0xc82350): no unlock check, its own release
Result draw_browser(const std::vector<Npc>& roster) {
    Result r;
    List list;
    init_list(list);
    try {
        std::vector<const Npc*> want;
        for (const Npc& n : roster) {
            if (!n.item || !on_tab(n, Tab::Crafters)) continue;
            want.push_back(&n);
            push(&list, &n);
        }
        r.listed = list.count;
        r.contents_ok = list.count == want.size() && std::equal(want.begin(), want.end(), list.data);
        if (list.cap > kRoom && list.data) game_release(list.alloc, list.data);
    } catch (const Fatal& e) {
        r.fatal = true;
        r.why = e.what();
    }
    return r;
}

// The game's 28 roster entries with a summon tool (11 crafters, 7 assistants, 10 without a workshop), then the mod's.
std::vector<Npc> make_roster(size_t villagers, size_t crafters = 0, size_t assistants = 0, size_t locked_villagers = 0) {
    std::vector<Npc> r;
    uint32_t item = 0x9000;
    const auto add = [&](size_t n, uint32_t workshop, bool assistant, bool unlocked) {
        for (size_t i = 0; i < n; ++i) r.push_back({workshop, assistant, item++, unlocked});
    };
    add(11, 0x500, false, true);
    add(7, 0x600, true, true);
    add(10, 0, false, true);
    add(villagers, 0, true, true);  // a townsfolk base carries the assistant flag and no workshop
    add(locked_villagers, 0, true, false);
    add(crafters, 0x700, false, true);
    add(assistants, 0x800, true, true);
    return r;
}

void fake_gate() {
    static KilnGateFunctionsApi api{};
    api.header = {sizeof api, KILN_GATE_FUNCTIONS_VERSION};
    api.info = [](uint32_t id, KilnGameFuncInfo* out) -> KilnResult {
        std::memset(out, 0, sizeof *out);
        out->size = sizeof *out;
        out->stable_id = id;
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = 0x1000;
        return KILN_OK;
    };
    api.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user, KilnHandle* out) -> KilnResult {
        if (g_refuse_subscribe) return KILN_ERR_UNAVAILABLE;
        g_sub.func_id = desc->func_id;
        g_sub.phase = desc->phase;
        g_sub.flags = desc->flags;
        g_sub.fn = fn;
        g_sub.user = user;
        ++g_sub.count;
        *out = 1;
        return KILN_OK;
    };
    api.unsubscribe = [](KilnHandle) -> KilnResult { return KILN_OK; };
    kiln::gate::functions::bind(&api);
}

// the game as shipped: a 65th entry stops it, and the limit is on unlocked entries of one tab
void test_as_shipped() {
    CHECK(!g_sub.fn);
    CHECK(draw_page(make_roster(54), Tab::Villagers).listed == 64);
    Result r = draw_page(make_roster(55), Tab::Villagers);
    CHECK(r.fatal && r.why == "No allocator set in BaseDynamicArray");
    CHECK(draw_page(make_roster(72), Tab::Villagers).fatal);  // the report: 72 added, none with an unlock requirement
    CHECK(!draw_page(make_roster(72), Tab::Crafters).fatal);  // townsfolk copies are not on the other tabs
    CHECK(!draw_page(make_roster(72), Tab::Assistants).fatal);
    CHECK(!draw_page(make_roster(54, 0, 0, 18), Tab::Villagers).fatal);  // locked entries are not listed
    CHECK(!draw_page(make_roster(0, 53), Tab::Crafters).fatal && draw_page(make_roster(0, 54), Tab::Crafters).fatal);
    CHECK(!draw_page(make_roster(0, 0, 57), Tab::Assistants).fatal && draw_page(make_roster(0, 0, 58), Tab::Assistants).fatal);
    CHECK(!draw_browser(make_roster(72)).fatal && draw_browser(make_roster(0, 54)).fatal);
}

// every way the service can be unable to help says so once on a client, and hooks nothing
void test_unavailable() {
    using namespace kiln::knowledge;
    g_side = KILN_SIDE_SERVER;
    directory_room_main();
    directory_room_wanted();
    CHECK(g_log.empty() && !g_sub.fn);
    g_side = KILN_SIDE_CLIENT;
    g_feature_on = false;
    directory_room_main();
    directory_room_wanted();
    CHECK(logged("cannot be made to hold them", KILN_LOG_WARN) == 1 && logged("feature quests.npc_directory_room") == 1);
    g_feature_on = true;
    g_missing_constant = "quests/npcdirlist.free_slot";
    g_log.clear();
    directory_room_main();
    directory_room_wanted();
    CHECK(logged("a symbol or constant of feature quests.npc_directory_room is missing", KILN_LOG_WARN) == 1);
    g_missing_constant.clear();
    g_room8 = 32;
    g_log.clear();
    directory_room_main();
    directory_room_wanted();
    CHECK(logged("list layout is not the one Kiln was written for", KILN_LOG_WARN) == 1);
    g_room8 = 64;
    CHECK(!g_sub.fn);
}

void test_installed() {
    using namespace kiln::knowledge;
    g_log.clear();
    g_asked.clear();
    directory_room_main();
    CHECK(!g_sub.fn);  // nothing is hooked until a mod adds roster NPCs
    directory_room_wanted();
    directory_room_wanted();
    CHECK(g_sub.count == 1 && g_sub.fn);
    CHECK(g_sub.func_id == kiln::gate::functions::quests::npcDirectoryListGrow::kStableId);
    CHECK(g_sub.phase == KILN_GF_PHASE_BEFORE && (g_sub.flags & KILN_GF_SUB_CHECKED));
    CHECK(logged("directory room: installed", KILN_LOG_INFO) == 1);

    g_heap = {};
    CHECK(draw_page(make_roster(54), Tab::Villagers).listed == 64 && g_heap.allocated == 0);  // inline room: nothing
    CHECK(logged("needs room for") == 0);

    const struct {
        size_t villagers, crafters, assistants;
    } cases[] = {{55, 0, 0}, {72, 0, 0}, {200, 0, 0}, {1000, 0, 0}, {0, 72, 0}, {0, 200, 0}, {0, 0, 72}, {0, 0, 200}};
    for (const auto& c : cases) {
        const std::vector<Npc> roster = make_roster(c.villagers, c.crafters, c.assistants);
        g_heap = {};
        for (int frame = 0; frame < 3; ++frame)  // the page draws every frame
            for (const Tab tab : {Tab::Crafters, Tab::Assistants, Tab::Villagers}) {
                const Result r = draw_page(roster, tab);
                if (r.fatal) std::printf("  %zu/%zu/%zu: fatal: %s\n", c.villagers, c.crafters, c.assistants, r.why.c_str());
                const size_t want = tab == Tab::Crafters ? 11 + c.crafters : tab == Tab::Assistants ? 7 + c.assistants : 10 + c.villagers;
                CHECK(!r.fatal && r.contents_ok && r.listed == want);
            }
        CHECK(g_heap.allocated > 0 && g_heap.released == g_heap.allocated);  // every block went back with its list
        const Result b = draw_browser(roster);
        CHECK(!b.fatal && b.contents_ok && b.listed == 11 + c.crafters);
        CHECK(g_heap.released == g_heap.allocated);
    }
    CHECK(logged("needs room for", KILN_LOG_INFO) == 1);  // said once
    CHECK(logged("", KILN_LOG_WARN) == 0);
}

// the names the service asks Kiln for are the ones the signature file defines
void test_names(const char* sigdb_json) {
    std::ifstream f(sigdb_json);
    std::stringstream ss;
    ss << f.rdbuf();
    const std::string src = ss.str();
    const size_t at = src.find("\"features\"");
    CHECK(at != std::string::npos);
    if (at == std::string::npos) return;
    const std::string features = src.substr(at);
    CHECK(g_asked.size() == 8);  // the feature and its seven constants
    for (const std::string& name : g_asked) {
        if (features.find("\"" + name + "\"") == std::string::npos) std::printf("  not in the signature file: %s\n", name.c_str());
        CHECK(features.find("\"" + name + "\"") != std::string::npos);
    }
}

// a refused installation (run by itself: the service tries once per process)
void test_refused() {
    using namespace kiln::knowledge;
    g_refuse_subscribe = true;
    directory_room_main();
    directory_room_wanted();
    directory_room_wanted();
    CHECK(!g_sub.fn && logged("the checked installation was refused", KILN_LOG_WARN) == 1);
}

}  // namespace

int main(int argc, char** argv) {
    fake_gate();
    if (argc > 1 && std::string(argv[1]) == "refused") {
        test_refused();
    } else {
        test_as_shipped();
        test_unavailable();
        test_installed();
        if (argc > 1) test_names(argv[1]);
    }
    if (g_failures) {
        std::printf("directory_room_test: %d FAILED\n", g_failures);
        return 1;
    }
    std::printf("directory_room_test: all passed\n");
    return 0;
}
