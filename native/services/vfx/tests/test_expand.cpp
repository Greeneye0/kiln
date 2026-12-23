// SPDX-License-Identifier: MIT
// expand.{h,cpp}, the writer of the game's VFX table size, over a buffer holding the constructor's instructions of client
// 27410447 (sha256 189a2b13...). No game, no Wine.
#include "expand.h"

#include <cstdio>
#include <cstring>
#include <map>
#include <new>
#include <string>
#include <vector>

namespace {

using namespace kvx;
using namespace kvx::expansion;

int failures = 0, passes = 0;
void check(bool ok, const std::string& what) {
    if (ok) {
        ++passes;
        return;
    }
    ++failures;
    std::fprintf(stderr, "FAIL: %s\n", what.c_str());
}

constexpr uintptr_t kImage = 0x140000000;
constexpr uintptr_t kSys = 0x600000000;  // where the reader's test puts the VFX system
constexpr uintptr_t kFrom = kImage + 0x19b800;  // the first byte of the buffer
constexpr uintptr_t kMapSite = kImage + 0x19b873, kTableSite = kImage + 0x19b8ac, kPendingSite = kImage + 0x19b9f2;
// the immediates, in the order of kSites
constexpr std::array<uintptr_t, kSiteCount> kOperands{kTableSite + 0x01, kPendingSite + 0x0a, kTableSite + 0x22, kTableSite + 0x2d,
                                                      kMapSite + 0x13};
constexpr std::array<uint32_t, kSiteCount> kStock{0x60000, 0x800, 0x800, 0x800, 0x800};
constexpr std::array<uint32_t, kSiteCount> kNew{0xc0000, 0x1000, 0x1000, 0x1000, 0x1000};

std::vector<uint8_t> parse_hex(const char* text) {
    std::vector<uint8_t> out;
    for (const char* p = text; *p;) {
        if (*p == ' ') {
            ++p;
            continue;
        }
        unsigned v = 0;
        std::sscanf(p, "%2x", &v);
        out.push_back(static_cast<uint8_t>(v));
        p += 2;
    }
    return out;
}

// how the k-th write (0-based) of a run fails
enum class Fail { none, refuses, writes_then_refuses, writes_then_throws };

struct Fake : Code {
    std::vector<uint8_t> bytes = std::vector<uint8_t>(0x300, 0xcc);
    std::map<std::string, uintptr_t> symbols{{"caps/VfxMapReserveSite", kMapSite},
                                             {"caps/VfxTableAllocationSite", kTableSite},
                                             {"caps/VfxPendingResizeSite", kPendingSite}};
    std::map<std::string, int64_t> constants{{"caps/vfx.table_stride", 0xc0}, {"caps/vfx.table_bytes", 0x60000},
                                             {"caps/vfx.pending_bits", 0x800}, {"caps/vfx.table_init_count", 0x800},
                                             {"caps/vfx.table_capacity", 0x800}, {"caps/vfx.map_limit_request", 0x800},
                                             {"caps/vfx.map", 0x1bd8}, {"caps/vfx.map_limit_relative", 0x50},
                                             {"vfx/map.cap", 0x1be8}, {"caps/vfx.table_capacity_offset", 0x1c40},
                                             {"caps/vfx.pending_count", 0x2100}, {"caps/vfx.table", 0x1c38},
                                             {"caps/vfx.alias", 0x2118}};
    Fail fail = Fail::none;
    int fail_at = -1;  // which patch call
    int patches = 0, unpatches = 0, writes = 0;
    std::vector<uintptr_t> stuck;  // addresses whose restoration does not happen (unpatch lies, write refuses)
    bool lying_unpatch = false;    // unpatch reports success and restores nothing (kiln.hooks' unpatch never reports a failed write)
    std::map<KilnHandle, std::pair<uintptr_t, std::vector<uint8_t>>> backups;
    KilnHandle next = 1;

    Fake() {
        put(kMapSite, "48 8d 8b d8 1b 00 00 44 89 ab 68 1b 00 00 45 33 c9 41 b8 00 08 00 00 48 8b d6 e8 2e d5 ff ff");
        put(kTableSite,
            "ba 00 00 06 00 44 88 ad 90 08 00 00 41 b8 08 00 00 00 48 8b ce e8 ba 1b 6f 00 48 89 83 38 1c 00 00 b9 00 08 00 00 "
            "48 c7 83 40 1c 00 00 00 08 00 00");
        put(kPendingSite, "45 33 c9 44 88 6c 24 20 41 b8 00 08 00 00 48 8d 8b f8 20 00 00 48 8b d6 e8 71 9c ea ff");
    }
    void put(uintptr_t at, const char* hex) {
        const auto v = parse_hex(hex);
        std::memcpy(bytes.data() + (at - kFrom), v.data(), v.size());
    }
    bool inside(uintptr_t at, size_t n) const { return at >= kFrom && at - kFrom <= bytes.size() && n <= bytes.size() - (at - kFrom); }
    uint32_t value(uintptr_t at) const {
        uint32_t v = 0;
        std::memcpy(&v, bytes.data() + (at - kFrom), sizeof v);
        return v;
    }
    void poke(uintptr_t at, uint32_t v) { std::memcpy(bytes.data() + (at - kFrom), &v, sizeof v); }
    bool is_stuck(uintptr_t at) const {
        for (uintptr_t s : stuck)
            if (s == at) return true;
        return false;
    }

    bool symbol(const char* name, uintptr_t* address) override {
        const auto it = symbols.find(name);
        if (it == symbols.end()) return false;
        *address = it->second;
        return true;
    }
    bool constant(const char* name, int64_t* out) override {
        const auto it = constants.find(name);
        if (it == constants.end()) return false;
        *out = it->second;
        return true;
    }
    bool read(uintptr_t at, void* out, size_t n) override {
        if (!inside(at, n)) return false;
        std::memcpy(out, bytes.data() + (at - kFrom), n);
        return true;
    }
    bool write(uintptr_t at, const void* data, size_t n) override {
        ++writes;
        if (!inside(at, n) || is_stuck(at)) return false;
        std::memcpy(bytes.data() + (at - kFrom), data, n);
        return true;
    }
    bool patch(uintptr_t at, const void* data, size_t n, KilnHandle* out) override {
        const int call = patches++;
        const Fail how = call == fail_at ? fail : Fail::none;
        if (how == Fail::refuses) return false;
        if (!inside(at, n)) return false;
        std::vector<uint8_t> before(bytes.begin() + (at - kFrom), bytes.begin() + (at - kFrom) + n);
        std::memcpy(bytes.data() + (at - kFrom), data, n);
        if (how == Fail::writes_then_refuses) return false;
        if (how == Fail::writes_then_throws) throw std::bad_alloc();
        backups[next] = {at, std::move(before)};
        *out = next++;
        return true;
    }
    bool unpatch(KilnHandle h) override {
        ++unpatches;
        const auto it = backups.find(h);
        if (it == backups.end()) return false;
        const auto [at, before] = it->second;
        backups.erase(it);
        if (lying_unpatch || is_stuck(at)) return true;  // reports success: the write underneath did not happen
        std::memcpy(bytes.data() + (at - kFrom), before.data(), before.size());
        return true;
    }
};

// Every value the table is made with fits the record memory: what rule 2 of the design promises in every partly written state.
bool safe(const Fake& f) {
    const uint64_t records = f.value(kOperands[0]) / 192;
    return records >= f.value(kOperands[2]) && records >= f.value(kOperands[3]);
}

void test_install_and_undo() {
    Fake f;
    const auto original = f.bytes;
    check(safe(f), "the stock values fit their record memory");
    auto expected = original;
    for (size_t i = 0; i < kSiteCount; ++i) std::memcpy(expected.data() + (kOperands[i] - kFrom), &kNew[i], sizeof(uint32_t));
    Handles handles{};
    check(apply(f, false, handles).status == Status::installed, "the five values are written");
    check(f.bytes == expected, "only the five immediates changed");
    check(f.patches == 5, "one patch per value");
    check(restore(f, handles) && f.bytes == original, "restore puts every byte back");
}

void test_nothing_written() {
    Handles handles{};
    for (size_t i = 0; i < kSiteCount; ++i) {
        Fake f;
        f.poke(kOperands[i], kStock[i] + 1);
        const auto before = f.bytes;
        const auto r = apply(f, false, handles);
        check(r.status == Status::differs && f.patches == 0 && f.bytes == before,
              std::string("a value that is not the stock one: nothing is written (") + kSites[i].name + ")");
    }
    for (const auto& site : kSites) {
        Fake f;
        f.constants[site.stock] = site.original * 2;
        const auto before = f.bytes;
        check(apply(f, false, handles).status == Status::differs && f.patches == 0 && f.bytes == before,
              std::string("a sigdb stock value that is not the expected one: nothing is written (") + site.name + ")");
        Fake g;
        g.constants.erase(site.stock);
        check(apply(g, false, handles).status == Status::differs && g.patches == 0, std::string("a missing constant: nothing is written (") + site.name + ")");
    }
    for (const char* name : {"caps/VfxMapReserveSite", "caps/VfxTableAllocationSite", "caps/VfxPendingResizeSite"}) {
        Fake f;
        f.symbols.erase(name);
        check(apply(f, false, handles).status == Status::differs && f.patches == 0, std::string("a missing symbol: nothing is written (") + name + ")");
    }
    Fake stride;
    stride.constants["caps/vfx.table_stride"] = 0xe0;
    check(apply(stride, false, handles).status == Status::differs && stride.patches == 0, "another record size: nothing is written");
    Fake late;
    const auto before = late.bytes;
    check(apply(late, true, handles).status == Status::late && late.patches == 0 && late.bytes == before,
          "the game's resources are starting: nothing is written");
}

void test_write_fails() {
    for (int k = 0; k < static_cast<int>(kSiteCount); ++k) {
        for (const Fail how : {Fail::refuses, Fail::writes_then_refuses, Fail::writes_then_throws}) {
            Fake f;
            const auto original = f.bytes;
            f.fail = how, f.fail_at = k;
            Handles handles{};
            const auto r = apply(f, false, handles);
            check(r.status == Status::write && r.what == std::string_view(kSites[k].name) && f.bytes == original,
                  "write " + std::to_string(k + 1) + " fails (" + std::to_string(static_cast<int>(how)) + "): everything is undone");
        }
    }
    Fake lying;
    const auto original = lying.bytes;
    lying.lying_unpatch = true;
    lying.fail = Fail::refuses, lying.fail_at = 4;
    Handles handles{};
    check(apply(lying, false, handles).status == Status::write && lying.bytes == original && lying.writes > 0,
          "an unpatch that claims success without restoring is repaired by a write");
}

void test_write_and_undo_fail() {
    for (int k = 0; k < static_cast<int>(kSiteCount); ++k) {
        for (const Fail how : {Fail::refuses, Fail::writes_then_refuses, Fail::writes_then_throws}) {
            // one site whose restoration does not happen, each in turn, and every site
            for (int j = -1; j <= k; ++j) {
                Fake f;
                f.fail = how, f.fail_at = k;
                if (j < 0)
                    for (uintptr_t at : kOperands) f.stuck.push_back(at);
                else
                    f.stuck.push_back(kOperands[j]);
                Handles handles{};
                const auto r = apply(f, false, handles);
                const std::string name = "write " + std::to_string(k + 1) + " fails (" + std::to_string(static_cast<int>(how)) +
                                         "), undo " + (j < 0 ? std::string("of all") : std::to_string(j + 1)) + " fails";
                check(safe(f), name + ": record memory is at least the loop count and the capacity");
                // the site that would not come back stays raised, so no earlier one may have been lowered past it
                // (a refused write never raised its own site: nothing to come back there)
                if (j >= 0 && (j < k || how != Fail::refuses)) {
                    bool below_stuck_raised = true;
                    for (int i = 0; i < j; ++i) below_stuck_raised &= f.value(kOperands[i]) == kNew[i];
                    check(r.status == Status::restore && below_stuck_raised,
                          name + ": nothing before the value that would not come back was lowered");
                }
            }
        }
    }
}

// What the code makes as it stands: the stock table, the larger one, and the smallest value of a mixed one.
void test_code_places() {
    Fake f;
    check(code_places(f) == 2048, "the stock code: 2,048 places");
    Handles handles{};
    apply(f, false, handles);
    check(code_places(f) == 4096, "the larger table's: 4,096");
    for (size_t i = 0; i < kSiteCount; ++i) {
        Fake g = f;
        g.poke(kOperands[i], kStock[i]);
        check(code_places(g) == 2048, std::string("one value at the stock one: 2,048 (") + kSites[i].name + ")");
    }
    for (int k = 0; k < static_cast<int>(kSiteCount); ++k) {  // written in part and stuck there: the map's number is the last
        Fake g;
        g.fail = Fail::refuses, g.fail_at = k;
        for (uintptr_t at : kOperands) g.stuck.push_back(at);
        apply(g, false, handles);
        check(code_places(g) == 2048, "write " + std::to_string(k + 1) + " refused, nothing undone: still 2,048");
    }
    Fake missing;
    missing.symbols.erase("caps/VfxPendingResizeSite");
    check(code_places(missing) == 0, "a site that does not resolve: not known");
}

void test_live_limit() {
    const auto agreed = [] {
        Table t;
        t.count_limit = 4096, t.record_capacity = 4096, t.pending_bits = 4096, t.map_slots = 8192;
        t.records = t.alias = 0x1234000;
        return t;
    };
    check(live_limit(agreed()) == 4096, "all agree on the larger table");
    Table t = agreed();
    t.count_limit = t.record_capacity = t.pending_bits = 2048, t.map_slots = 4096;
    check(live_limit(t) == 2048, "all agree on the stock table");
    t = agreed();
    t.count_limit = 3000;
    check(live_limit(t) == 3000, "a short count limit");
    t = agreed();
    t.record_capacity = 2048;
    check(live_limit(t) == 2048, "a short record capacity");
    t = agreed();
    t.pending_bits = 2048;
    check(live_limit(t) == 2048, "short pending bits");
    t = agreed();
    t.map_slots = 4096;
    check(live_limit(t) == 4095, "a short map: its slots less one");
    t = agreed();
    t.records = 0;
    check(live_limit(t) == 2048, "a null record pointer");
    t = agreed();
    t.alias = 0;
    check(live_limit(t) == 2048, "a null alias pointer");
    t = agreed();
    t.alias += 0xc0;
    check(live_limit(t) == 2048, "the table and its alias differ");
    t = agreed();
    t.record_capacity = 0;
    check(live_limit(t) == 2048, "a field that reads as nothing");
    t = agreed();
    t.count_limit = 1u << 30, t.record_capacity = 1ull << 40, t.pending_bits = 1ull << 40, t.map_slots = 1ull << 41;
    check(live_limit(t) == 4096, "never more than Kiln's own larger table");
    check(live_limit(Table{}) == 2048, "a table that was not read");
}

void test_read_table() {
    Fake f;
    Fields fields;
    check(read_fields(f, &fields), "every offset resolves");
    check(fields.count_limit == 0x1c28 && fields.map_slots == 0x1be8 && fields.record_capacity == 0x1c40 && fields.pending_bits == 0x2100 &&
              fields.records == 0x1c38 && fields.alias == 0x2118,
          "the offsets are the audited ones");
    for (const char* name : {"caps/vfx.map", "caps/vfx.map_limit_relative", "vfx/map.cap", "caps/vfx.table_capacity_offset",
                             "caps/vfx.pending_count", "caps/vfx.table", "caps/vfx.alias"}) {
        Fake g;
        g.constants.erase(name);
        Fields none;
        check(!read_fields(g, &none), std::string("a missing offset: ") + name);
    }

    // the structure itself is read from a second buffer: the fake reads inside one, so give it the constructor's memory
    struct System : Fake {
        std::vector<uint8_t> sys = std::vector<uint8_t>(0x2200, 0);
        bool fail_read = false;
        bool read(uintptr_t at, void* out, size_t n) override {
            if (fail_read && at == kSys + 0x2100) return false;
            if (at >= kSys && at - kSys <= sys.size() && n <= sys.size() - (at - kSys)) {
                std::memcpy(out, sys.data() + (at - kSys), n);
                return true;
            }
            return Fake::read(at, out, n);
        }
        void field(size_t offset, uint64_t v, size_t n) { std::memcpy(sys.data() + offset, &v, n); }
    } s;
    s.field(0x1c28, 4096, 4), s.field(0x1c40, 4096, 8), s.field(0x2100, 4096, 8), s.field(0x1be8, 8192, 8);
    s.field(0x1c38, 0xabc000, 8), s.field(0x2118, 0xabc000, 8);
    check(live_limit(read_table(s, kSys, fields)) == 4096, "a larger table read from the system");
    s.field(0x1c2c, 1611, 4);
    check(live_limit(read_table(s, kSys, fields)) == 4096, "the number registered does not matter");
    s.fail_read = true;
    check(live_limit(read_table(s, kSys, fields)) == 2048, "a field that cannot be read");
    check(live_limit(read_table(s, 0, fields)) == 2048, "no system");
}

// What the system does not keep: the records allocated and the records initialised, from the constructor's code.
void test_code_records() {
    Fake f;
    check(code_records(f) == 2048, "the stock code makes 2,048 records");
    Handles handles{};
    check(apply(f, false, handles).status == Status::installed && code_records(f) == 4096, "Kiln's makes 4,096");
    f.poke(kOperands[2], 0x800);
    check(code_records(f) == 2048, "a loop that fills 2,048 of them");
    f.poke(kOperands[2], 0x1000), f.poke(kOperands[0], 0x60000);
    check(code_records(f) == 2048, "memory for 2,048 of them");
    f.symbols.erase("caps/VfxTableAllocationSite");
    check(code_records(f) == 0, "a site that does not resolve");
}

}  // namespace

int main() {
    test_install_and_undo();
    test_nothing_written();
    test_write_fails();
    test_write_and_undo_fail();
    test_code_places();
    test_live_limit();
    test_read_table();
    test_code_records();
    std::printf("vfx expansion: %d passed, %d failed\n", passes, failures);
    return failures != 0;
}
