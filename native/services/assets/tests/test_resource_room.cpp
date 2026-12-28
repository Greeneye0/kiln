// SPDX-License-Identifier: MIT
// Room for the game's resource data (../resource_room.h): the sums over a .kfc as the game makes them, and the change of the area
// over a made-up address space.
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <map>

#include "resource_room.h"

using namespace ka::room;

static int g_checks = 0;
#define CHECK(x)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(x)) std::printf("FAIL line %d: %s\n", __LINE__, #x), std::exit(1); \
    } while (0)

struct Bytes final : Source {
    std::vector<uint8_t> b;
    bool broken = false;  // reads fail although the size is known
    uint64_t extra = 0;
    size_t calls = 0, bytes = 0;
    uint64_t size() override { return b.size() + extra; }
    bool read(uint64_t at, void* out, size_t n) override {
        ++calls;
        bytes += n;
        if (broken || at > b.size() || n > b.size() - at) return false;
        std::memcpy(out, b.data() + at, n);
        return true;
    }
    void put(size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); }
};

struct Stream {
    uint32_t raw;
    std::vector<uint32_t> chunks;  // sizes, one after another
};

// A .kfc's header with the two tables; the streams' table at 0x90.
static Bytes kfc(const std::vector<Stream>& streams) {
    Bytes f;
    std::vector<uint32_t> s, c;
    for (const Stream& x : streams) {
        s.insert(s.end(), {x.raw, 7u, 1u, uint32_t(c.size() / 5), uint32_t(x.chunks.size())});
        uint32_t at = 0;
        for (const uint32_t n : x.chunks) c.insert(c.end(), {0u, 4096u, 9u, at, n}), at += n;
    }
    f.b.resize(0x90 + (s.size() + c.size()) * 4);
    std::memcpy(f.b.data(), "KFC4", 4);
    f.put(4, uint32_t(f.b.size()));
    f.put(0x30, 0x60), f.put(0x34, uint32_t(streams.size()));
    f.put(0x88, uint32_t(8 + s.size() * 4)), f.put(0x8c, uint32_t(c.size() / 5));
    std::memcpy(f.b.data() + 0x90, s.data(), s.size() * 4);
    std::memcpy(f.b.data() + 0x90 + s.size() * 4, c.data(), c.size() * 4);
    return f;
}

constexpr uint32_t kRoom = 490u << 20;

static void reader() {
    Bytes f = kfc({{3000, {1000, 1500, 500}}});
    CHECK(needed(f).why.empty() && needed(f).bytes == 3000);
    f = kfc({{kRoom, {kRoom - 5, 5}}});
    CHECK(needed(f).why.empty() && needed(f).bytes == kRoom);
    f = kfc({{kRoom + 1, {kRoom, 1}}});
    CHECK(needed(f).why.empty() && needed(f).bytes == uint64_t(kRoom) + 1);
    // the streams lie one behind the other, by their own sizes
    f = kfc({{3000, {1000}}, {50, {50}}});
    CHECK(needed(f).bytes == 3050);
    // a size that says more than the chunks write: only what is written counts
    f = kfc({{0xFFFFFFFF, {1000}}});
    CHECK(needed(f).why.empty() && needed(f).bytes == 1000);
    // sums past 32 bits
    f = kfc({{0xFFFFFFFF, {0xFFFFFFFF}}, {0xFFFFFFFF, {0xFFFFFFFF}}});
    CHECK(needed(f).why.empty() && needed(f).bytes == 2ull * 0xFFFFFFFF);
    f = kfc(std::vector<Stream>(17, {0xFFFFFFFF, {0xFFFFFFFF}}));
    CHECK(!needed(f).why.empty());  // more than kMost
    f = kfc({{0xFFFFFFFF, {0xFFFFFFFF}}});
    f.put(0x90 + 20 + 12, 0xFFFFFFFF);  // the chunk's place and size together pass 32 bits
    CHECK(!needed(f).why.empty());
}

static void damaged() {
    const Bytes good = kfc({{3000, {1000, 1500, 500}}});
    for (size_t n = 0; n < good.b.size(); ++n) {  // cut off anywhere
        Bytes f = good;
        f.b.resize(n);
        CHECK(!needed(f).why.empty());
    }
    const auto bad = [&](size_t at, uint32_t v) {
        Bytes f = good;
        f.put(at, v);
        return !needed(f).why.empty();
    };
    CHECK(bad(0, 0x3143464B));  // KFC1
    CHECK(bad(4, uint32_t(good.b.size() - 1)));  // last byte in file padding, outside the data the game reads
    CHECK(bad(4, 0) && bad(4, uint32_t(good.b.size() + 1)));
    CHECK(bad(0x30, 8) && bad(0x88, 8));  // a table in the header or shared with the other table
    CHECK(bad(0x90 + 16, 0));
    Bytes repeated = kfc({{kRoom, {kRoom}}, {kRoom, {kRoom}}});
    repeated.put(0x90 + 20 + 12, 0);  // both streams name the same chunk and would trigger growth
    CHECK(!needed(repeated).why.empty());
    Bytes huge = good;
    huge.extra = 1ull << 40;  // the real files have padding too
    CHECK(needed(huge).bytes == 3000 && huge.calls == 3 && huge.bytes == 0x90 + 4 * 20);
    for (const size_t at : {size_t(0x30), size_t(0x88)}) {
        for (const uint32_t rel : {0u, 0x7FFFFFFFu, 0x80000000u, 0xFFFFFFFFu}) CHECK(bad(at, rel));
        for (const uint32_t count : {0u, 5u, 257u, 0x0FFFFFFFu, 0xFFFFFFFFu}) CHECK(bad(at + 4, count));
    }
    CHECK(bad(0x90 + 12, 1) && bad(0x90 + 12, 0xFFFFFFFF) && bad(0x90 + 16, 4) && bad(0x90 + 16, 0xFFFFFFFF));  // chunks that are not there
    CHECK(bad(0x90, 2999));                                                                                       // a chunk behind its stream
    Bytes f = good;
    f.broken = true;
    CHECK(!needed(f).why.empty());
    // any single damaged word: an answer, never a read outside the file (the sanitizers watch)
    for (size_t at = 0; at + 4 <= good.b.size(); at += 4)
        for (const uint32_t v : {0u, 1u, 0x7FFFFFFFu, 0x80000000u, 0xFFFFFFFFu}) {
            Bytes g = good;
            g.put(at, v);
            (void)needed(g);
        }
}

// Allocations by address; `limit`: bytes the system still gives.
struct Fake : Memory {
    struct A {
        uint64_t size;
        bool plain = true, committed = true;
    };
    std::map<uintptr_t, A> a;
    uint64_t limit = 1ull << 50;
    uintptr_t next = 0x700000000000;
    bool steal = false, refuse_decommit = false;
    bool query(uintptr_t at, Region* out) override {
        for (const auto& [base, x] : a) {
            if (at < base) return *out = {at, base - at, 0, true, false}, true;
            if (at < base + x.size) return *out = {at, base + x.size - at, base, false, x.plain && x.committed}, true;
        }
        return *out = {at, 0x7FFF00000000 - at, 0, true, false}, true;
    }
    uintptr_t alloc(uintptr_t at, uint64_t size) override {
        if (size > limit) return 0;
        if (!at) at = next, next += size + 0x10000;
        for (const auto& [base, x] : a)
            if (at < base + x.size && base < at + size) return 0;
        limit -= size;
        a[at] = {size};
        return at;
    }
    bool release(uintptr_t at) override {
        limit += a.at(at).size;
        a.erase(at);
        if (steal) a[at] = {0x10000}, limit = 0;  // another thread takes the address and the last of the commit
        return true;
    }
    bool decommit(uintptr_t at, uint64_t) override {
        if (refuse_decommit) return false;
        limit += a.at(at).size, a.at(at).committed = false;
        return true;
    }
};

static void area() {
    constexpr uintptr_t at = 0x20000000000;
    constexpr uint64_t need = uint64_t(kRoom) + 1, want = 507ull << 20;
    CHECK(new_size(need) == want && new_size(kRoom) == 506ull << 20);
    {  // no spare commit and a competing allocation: never give up the game's reservation, even for an instant
        Fake m;
        m.a[at] = {kRoom}, m.steal = true, m.limit = 0;
        const Made r = make(m, at, kRoom, need);
        CHECK(!r.why.empty() && r.at == at && r.size == kRoom && m.a.at(at).size == kRoom && m.a.at(at).committed);
    }
    {  // free addresses behind it: keep the replacement near, with only one area committed
        Fake m;
        m.a[at] = {kRoom}, m.steal = true;
        const Made r = make(m, at, kRoom, need);
        CHECK(r.why.empty() && r.at == at + kRoom && r.size == want && m.a.at(r.at).size == want);
        CHECK(m.a.at(at).size == kRoom && !m.a.at(at).committed && m.a.at(r.at).committed);
        // asked again: the room is there already
        const Made again = make(m, r.at, r.size, need);
        CHECK(again.why.empty() && again.at == r.at && again.size == want && m.a.size() == 2);
    }
    {  // something close behind it: another address, and the old one gives its memory back but keeps its addresses
        Fake m;
        m.a[at] = {kRoom}, m.a[at + kRoom + 0x100000] = {0x10000};
        const Made r = make(m, at, kRoom, need);
        CHECK(r.why.empty() && r.at != at && r.size == want && m.a[r.at].size == want && m.a.count(at) && !m.a[at].committed);
    }
    {  // cannot return the old commit: discard only Kiln's allocation
        Fake m;
        m.a[at] = {kRoom}, m.refuse_decommit = true;
        const Made r = make(m, at, kRoom, need);
        CHECK(!r.why.empty() && r.at == at && r.size == kRoom && m.a.size() == 1 && m.a.at(at).committed);
    }
    {  // no memory for a larger one: the game's own is there again
        Fake m;
        m.a[at] = {kRoom}, m.limit = 1000;
        const Made r = make(m, at, kRoom, need);
        CHECK(!r.why.empty() && r.at == at && r.size == kRoom && m.a[at].size == kRoom && m.a[at].committed);
        m.a[at + kRoom + 0x100000] = {0x10000};
        const Made other = make(m, at, kRoom, need);
        CHECK(!other.why.empty() && other.at == at && m.a[at].committed);
    }
    {  // not the memory Kiln expects: nothing is touched
        Fake m;
        m.a[at] = {kRoom, false};
        CHECK(!make(m, at, kRoom, need).why.empty() && m.a[at].size == kRoom);
        CHECK(!make(m, at + 0x10000, kRoom, need).why.empty());
        CHECK(!make(m, at - 0x10000, kRoom, need).why.empty());
        m.a[at] = {kRoom / 2};
        CHECK(!make(m, at, kRoom, need).why.empty() && m.a[at].size == kRoom / 2);
        m.a[at] = {kRoom + 0x10000};
        CHECK(!make(m, at, kRoom, need).why.empty() && m.a.at(at).committed && m.a.size() == 1);
    }
}

namespace ka {
using DWORD = uint32_t;
using HANDLE = Bytes*;
constexpr HANDLE INVALID_HANDLE_VALUE = nullptr;
constexpr DWORD GENERIC_READ = 1, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4, OPEN_EXISTING = 3, MAXDWORD = UINT32_MAX;
struct LARGE_INTEGER { int64_t QuadPart; };
struct OVERLAPPED { DWORD Offset, OffsetHigh; };
Bytes disk;
bool writer = false, open = false, g_client = true;
std::wstring widen(const std::string& s) { return {s.begin(), s.end()}; }
HANDLE CreateFileW(const wchar_t*, DWORD, DWORD share, void*, DWORD, DWORD, void*) {
    if (writer && (share & FILE_SHARE_WRITE) == 0) return nullptr;
    open = true;
    return &disk;
}
void CloseHandle(HANDLE) { open = false; }
bool GetFileSizeEx(HANDLE h, LARGE_INTEGER* n) { return n->QuadPart = h->size(), true; }
bool ReadFile(HANDLE h, void* p, DWORD n, DWORD* got, OVERLAPPED* o) {
    *got = n;
    return h->read(o->Offset, p, n);
}
constexpr int KILN_PATH_GAME = 0;
std::string api_path(int) { return "default"; }
bool rd(uintptr_t at, void* p, size_t n) {
    if (at == 1) return false;
    std::memcpy(p, reinterpret_cast<void*>(at), n);
    return true;
}
char line[1024];
int warnings = 0, queries = 0;
#define LOGW(...) (++warnings, std::snprintf(line, sizeof line, __VA_ARGS__))
#define LOGI(...) std::snprintf(line, sizeof line, __VA_ARGS__)
constexpr uintptr_t original = 0x20000000000;
struct ProcessMemory final : Fake {
    ProcessMemory() { a[original] = {kRoom}; }
    bool query(uintptr_t at, Region* out) override {
        CHECK(!open);  // no file sharing restrictions held while changing memory
        ++queries;
        if (at == original || at == original + kRoom) return Fake::query(at, out);
        *out = {at, 16, at, false, true};  // the settings on the stack
        return true;
    }
};
namespace gf::assets::resourceInit {
struct BeforeEvent {
    void* cfg;
    bool cancelled() const { return false; }
};
}
#include "resource_init.inc"

void init() {
    const char name[] = "other.kfc";
    struct Settings { uint64_t pad; InitArea area; uint64_t pad2; InitArea text; };
    Settings cfg{0, {original, kRoom}, 0, {reinterpret_cast<uintptr_t>(name), sizeof name - 1}};
    gf::assets::resourceInit::BeforeEvent ev{&cfg};
    g_init_area = offsetof(Settings, area), g_init_kfc = offsetof(Settings, text);
    disk = kfc({{kRoom, {kRoom}}});
    on_init_before(ev);
    CHECK(!open && !queries && !warnings && std::strstr(line, "fits") && cfg.area.at == original && cfg.area.size == kRoom);
    disk = kfc({{kRoom + 1, {kRoom, 1}}});
    cfg.text.at = 1;  // unreadable path, the default file would trigger growth
    on_init_before(ev);
    CHECK(!queries && warnings == 1 && cfg.area.at == original && cfg.area.size == kRoom);
    cfg.text.at = reinterpret_cast<uintptr_t>(name);
    writer = true;
    on_init_before(ev);
    CHECK(!open && !queries && warnings == 2 && cfg.area.at == original && cfg.area.size == kRoom);
    writer = false;
    g_init_area = 0;  // missing probe: numbers only
    on_init_before(ev);
    CHECK(!queries && warnings == 3 && std::strstr(line, "513,802,241") && std::strstr(line, "513,802,240"));
    g_init_area = offsetof(Settings, area);
    check_resource_room(0);  // the hook itself could not be installed
    CHECK(!queries && warnings == 4 && std::strstr(line, "default") && std::strstr(line, "513,802,241") &&
          std::strstr(line, "513,802,240") && std::strstr(line, "may stop"));
    on_init_before(ev);
    CHECK(!open && queries && warnings == 4 && std::strstr(line, "Kiln made room") && cfg.area.at != original &&
          cfg.area.size == new_size(kRoom + 1));
}
}  // namespace ka

int main() {
    reader(), damaged(), area(), ka::init();
    CHECK(digits(0) == "0" && digits(999) == "999" && digits(1000) == "1,000" && digits(513802240) == "513,802,240");
    std::printf("PASS assets.resource-room: %d checks\n", g_checks);
}
