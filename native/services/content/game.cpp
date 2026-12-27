// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.content's guarded reads and writes under the definitions kinds)
// kiln.content: everything that touches game memory directly. Each __try function holds only plain data (no C++
// objects with destructors), as SEH requires; the callers build strings and vectors outside.
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>

#include "../../core/src/private_pages.h"
#include "content.h"
#include "game_functions/content.g.h"
#include "guard_code.h"
#include "nearwin.h"

namespace kc {

Engine E;

uint32_t fnv1a(const void* data, size_t n) {
    const auto* p = static_cast<const uint8_t*>(data);
    uint32_t h = 0x811c9dc5u;
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 0x01000193u;
    return h;
}

std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>((c >= 'A' && c <= 'Z') ? c - 'A' + 'a' : c);
    return s;
}

// keen::Guid in memory: {u32 data1; u16 data2; u16 data3; u8 data4[8]} (Windows layout), printed the usual way.
std::string guid_text(const uint8_t g[16]) {
    uint32_t d1;
    uint16_t d2, d3;
    std::memcpy(&d1, g, 4);
    std::memcpy(&d2, g + 4, 2);
    std::memcpy(&d3, g + 6, 2);
    char b[40];
    std::snprintf(b, sizeof b, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x", d1, d2, d3, g[8], g[9], g[10], g[11],
                  g[12], g[13], g[14], g[15]);
    return b;
}

std::string ref_text(const uint8_t g[16]) {
    return std::all_of(g, g + 16, [](uint8_t b) { return b == 0; }) ? "none" : guid_text(g);
}

bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned d1, d2, d3, b[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x", &d1, &d2, &d3, &b[0], &b[1],
                                      &b[2], &b[3], &b[4], &b[5], &b[6], &b[7]) != 11)
        return false;
    const uint32_t v1 = d1;
    const uint16_t v2 = static_cast<uint16_t>(d2), v3 = static_cast<uint16_t>(d3);
    std::memcpy(out, &v1, 4);
    std::memcpy(out + 4, &v2, 2);
    std::memcpy(out + 6, &v3, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(b[i]);
    return true;
}

bool rd(uintptr_t address, void* out, size_t n) {
    if (!address || address < 0x10000 || address > UINTPTR_MAX - n) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(address), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

std::string read_text(uintptr_t ptr, uint64_t len) {
    char buf[513];
    if (!ptr || len == 0 || len > 512 || !rd(ptr, buf, static_cast<size_t>(len))) return {};
    return std::string(buf, static_cast<size_t>(len));
}

std::string read_blob_string(uintptr_t field) {
    int32_t off = 0;
    uint32_t len = 0;
    if (!rdv(field, off) || !rdv(field + 4, len) || off == 0 || len == 0 || len > 512) return {};
    std::string s = read_text(field + static_cast<intptr_t>(off), len);
    for (char c : s)
        if (static_cast<unsigned char>(c) < 0x20 || static_cast<unsigned char>(c) >= 0x7F) return {};
    return s;
}

uintptr_t type_by_hash(uint32_t hash) {
    if (!E.reflection) return 0;
    const auto r = kiln::gate::functions::content::typeByHash::call(g_owner, hash);
    return r.ok() ? reinterpret_cast<uintptr_t>(r.value) : 0;
}

// ---- the game's HashMap<u32, u64> (bits, capacity, keys, values, count at E.hm_*) ----
static bool map_header(uintptr_t map, uint64_t* cap, uint32_t* count, uintptr_t* bits, uintptr_t* keys,
                       uintptr_t* values) {
    if (!rdv(map + E.hm_cap, *cap) || !rdv(map + E.hm_count, *count) || !rdv(map + E.hm_bits, *bits) ||
        !rdv(map + E.hm_keys, *keys) || !rdv(map + E.hm_values, *values))
        return false;
    return *cap && (*cap & (*cap - 1)) == 0 && *cap <= (1ull << 24) && *count <= *cap && *bits && *keys && *values;
}

uint32_t map_count(uintptr_t map) {
    uint64_t cap;
    uint32_t count;
    uintptr_t bits, keys, values;
    return map_header(map, &cap, &count, &bits, &keys, &values) ? count : 0;
}

static bool map_copy(uintptr_t bits, uintptr_t keys, uintptr_t values, uint64_t cap, uint32_t* k, uint64_t* v,
                     uint32_t room, uint32_t* n) {
    __try {
        const auto* b = reinterpret_cast<const uint64_t*>(bits);
        const auto* ks = reinterpret_cast<const uint32_t*>(keys);
        const auto* vs = reinterpret_cast<const uint64_t*>(values);
        *n = 0;
        for (uint64_t i = 0; i < cap && *n < room; ++i) {
            if (!((b[i >> 6] >> (i & 63)) & 1)) continue;
            k[*n] = ks[i];
            v[*n] = vs[i];
            ++*n;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool map_read(uintptr_t map, std::vector<uint32_t>* keys, std::vector<uint64_t>* values) {
    uint64_t cap;
    uint32_t count;
    uintptr_t bits, ks, vs;
    if (!map_header(map, &cap, &count, &bits, &ks, &vs)) return false;
    keys->assign(count + 16, 0);
    values->assign(count + 16, 0);
    uint32_t n = 0;
    if (!map_copy(bits, ks, vs, cap, keys->data(), values->data(), static_cast<uint32_t>(keys->size()), &n)) return false;
    keys->resize(n);
    values->resize(n);
    return n == count;
}

// ---- writes ----
static bool guarded_copy(uintptr_t dst, const void* src, size_t n) {
    __try {
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

namespace {
std::atomic<uint64_t> g_direct{0}, g_unprotected{0}, g_protect_calls{0}, g_refused{0};
}
WriteStats write_stats() { return WriteStats{g_direct.load(), g_unprotected.load(), g_protect_calls.load(), g_refused.load()}; }

static bool writable(DWORD protect) {
    if (protect & PAGE_GUARD) return false;
    const DWORD p = protect & 0xFF;
    return p == PAGE_READWRITE || p == PAGE_WRITECOPY || p == PAGE_EXECUTE_READWRITE || p == PAGE_EXECUTE_WRITECOPY;
}

static bool plain_readonly(DWORD protect) {
    return !(protect & PAGE_GUARD) && (protect & 0xFF) == PAGE_READONLY;
}

namespace {
// Fallback private-allocation cache used only when QueryVirtualMemoryInformation is unavailable (e.g. Wine or pre-Win10).
// Cleared whenever g_write_batch_epoch moves (world_reset) or a VirtualQuery finds a page free/non-private.
std::mutex g_priv_mu;
kiln::pages::PrivateRuns g_priv_runs;
uint64_t g_priv_epoch = 0;

uintptr_t cached_private_end(uintptr_t lo, uintptr_t hi) {
    const uint64_t ep = g_write_batch_epoch.load(std::memory_order_acquire);
    std::lock_guard lock(g_priv_mu);
    if (g_priv_epoch != ep) {
        g_priv_runs.clear();
        g_priv_epoch = ep;
        return 0;
    }
    return g_priv_runs.find_end(lo, hi);
}

void cache_private_remember(uintptr_t lo, uintptr_t hi) {
    const uint64_t ep = g_write_batch_epoch.load(std::memory_order_acquire);
    std::lock_guard lock(g_priv_mu);
    if (g_priv_epoch != ep) {
        g_priv_runs.clear();
        g_priv_epoch = ep;
    }
    g_priv_runs.remember(lo, hi);
}

void cache_private_drop(uintptr_t addr) {
    std::lock_guard lock(g_priv_mu);
    g_priv_runs.drop(addr);
}
}  // namespace

size_t write_batch(std::vector<Write>& w, uintptr_t* failed) {
    if (failed) *failed = 0;
    if (w.empty()) return 0;
    std::sort(w.begin(), w.end(), [](const Write& a, const Write& b) { return a.addr < b.addr; });
    constexpr uintptr_t kPage = kiln::pages::kPage;
    size_t done = 0;

    auto record_fail = [&](uintptr_t addr) {
        if (failed && !*failed) *failed = addr;
    };

    auto page_span = [&](const Write& wr, uintptr_t* lo, uintptr_t* hi) -> bool {
        if (!wr.addr || !wr.n || wr.n > sizeof(wr.bytes) || wr.addr > UINTPTR_MAX - wr.n) return false;
        *lo = wr.addr & ~(kPage - 1);
        const uintptr_t last = (wr.addr + wr.n - 1) & ~(kPage - 1);
        if (last > UINTPTR_MAX - kPage) return false;
        *hi = last + kPage;
        return true;
    };

    // Returns the exclusive end of the MEM_PRIVATE allocation covering [lo, hi), or 0 if not private / unknown.
    // On Windows 10+, query_region() asks the VAD directly (~0.2 us, no page-table walk).
    auto private_span_end = [&](uintptr_t lo, uintptr_t hi, bool* live_vad) -> uintptr_t {
        kiln::pages::RegionInfo ri{};
        const auto rs = kiln::pages::query_region(lo, &ri);
        if (rs == kiln::pages::RegionStatus::ok) {
            *live_vad = true;
            if (!ri.is_private || ri.size > UINTPTR_MAX - ri.base) return 0;
            const uintptr_t end = ri.base + ri.size;
            if (hi <= end) return end;
            // 2-page write straddling the end of one VAD into the next: both VADs must be MEM_PRIVATE.
            kiln::pages::RegionInfo ri2{};
            if (kiln::pages::query_region(lo + kPage, &ri2) == kiln::pages::RegionStatus::ok && ri2.is_private &&
                ri2.size <= UINTPTR_MAX - ri2.base && hi <= ri2.base + ri2.size)
                return ri2.base + ri2.size;
            return 0;
        }
        if (rs == kiln::pages::RegionStatus::free_or_invalid) {
            *live_vad = true;
            return 0;
        }
        *live_vad = false;
        return cached_private_end(lo, hi);
    };

    // Exact per-page VirtualQuery fallback for refused, unmapped, non-private, guard, no-access, or mixed-straddling writes.
    auto slow_write_one = [&](const Write& wr) {
        uintptr_t lo = 0, hi = 0;
        if (!page_span(wr, &lo, &hi)) {
            record_fail(wr.addr);
            return;
        }
        const size_t count = (hi - lo) / kPage;  // 1 or 2
        MEMORY_BASIC_INFORMATION mbi[2]{};
        bool all_rw = true;
        for (size_t p = 0; p < count; ++p) {
            const uintptr_t pg = lo + p * kPage;
            if (!VirtualQuery(reinterpret_cast<void*>(pg), &mbi[p], sizeof mbi[p]) || mbi[p].State != MEM_COMMIT) {
                cache_private_drop(pg);
                record_fail(wr.addr);
                return;
            }
            if (mbi[p].Type != MEM_PRIVATE || (!writable(mbi[p].Protect) && !plain_readonly(mbi[p].Protect))) {
                if (mbi[p].Type != MEM_PRIVATE) cache_private_drop(pg);
                ++g_refused;
                record_fail(wr.addr);
                return;
            }
            if (!writable(mbi[p].Protect)) all_rw = false;
        }
        for (size_t p = 0; p < count; ++p) {
            const uintptr_t abase = reinterpret_cast<uintptr_t>(mbi[p].AllocationBase);
            const uintptr_t bbase = reinterpret_cast<uintptr_t>(mbi[p].BaseAddress);
            const uintptr_t rend = bbase + mbi[p].RegionSize;
            cache_private_remember(abase && abase <= bbase ? abase : bbase, rend);
        }
        if (all_rw) {
            if (guarded_copy(wr.addr, wr.bytes, wr.n)) ++done, ++g_direct;
            else record_fail(wr.addr);
            return;
        }
        // Unlock only the PAGE_READONLY page(s) of this write, keeping any adjacent RW page RW.
        if (count == 2 && plain_readonly(mbi[0].Protect) && plain_readonly(mbi[1].Protect) &&
            mbi[0].Protect == mbi[1].Protect) {
            DWORD old = 0;
            if (!VirtualProtect(reinterpret_cast<void*>(lo), hi - lo, PAGE_READWRITE, &old)) {
                record_fail(wr.addr);
                return;
            }
            if (plain_readonly(old)) {
                ++g_protect_calls;
                if (guarded_copy(wr.addr, wr.bytes, wr.n)) ++done, ++g_unprotected;
                else record_fail(wr.addr);
                DWORD dummy = 0;
                VirtualProtect(reinterpret_cast<void*>(lo), hi - lo, old, &dummy);
            } else {
                DWORD dummy = 0;
                VirtualProtect(reinterpret_cast<void*>(lo), kPage, old, &dummy);
                VirtualProtect(reinterpret_cast<void*>(lo + kPage), kPage, mbi[1].Protect, &dummy);
                record_fail(wr.addr);
            }
            return;
        }
        DWORD old[2]{};
        bool unlocked[2]{};
        bool ok = true;
        for (size_t p = 0; p < count; ++p) {
            if (!plain_readonly(mbi[p].Protect)) continue;
            if (!VirtualProtect(reinterpret_cast<void*>(lo + p * kPage), kPage, PAGE_READWRITE, &old[p])) {
                ok = false;
                break;
            }
            unlocked[p] = true;
            if (!plain_readonly(old[p])) {
                ok = false;
                break;
            }
        }
        if (ok) {
            ++g_protect_calls;
            if (guarded_copy(wr.addr, wr.bytes, wr.n)) ++done, ++g_unprotected;
            else record_fail(wr.addr);
        } else {
            record_fail(wr.addr);
        }
        for (size_t p = 0; p < count; ++p) {
            if (!unlocked[p]) continue;
            DWORD dummy = 0;
            VirtualProtect(reinterpret_cast<void*>(lo + p * kPage), kPage, old[p], &dummy);
        }
    };

    // Fallback clustered step using VirtualQuery when QueryWorkingSetEx is unavailable (e.g. Wine/Proton, where
    // VirtualQuery does not walk page tables). Preserves 16-page gap-splitting clustering and write_stats().
    auto vq_cluster_step = [&](size_t idx) -> size_t {
        uintptr_t lo = 0, hi = 0;
        if (!page_span(w[idx], &lo, &hi)) {
            record_fail(w[idx].addr);
            return idx + 1;
        }
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(reinterpret_cast<void*>(lo), &mbi, sizeof mbi) || mbi.State != MEM_COMMIT) {
            cache_private_drop(lo);
            record_fail(w[idx].addr);
            return idx + 1;
        }
        const uintptr_t reg_end = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
        if (hi > reg_end || mbi.Type != MEM_PRIVATE || (!writable(mbi.Protect) && !plain_readonly(mbi.Protect))) {
            slow_write_one(w[idx]);
            return idx + 1;
        }
        const uintptr_t abase = reinterpret_cast<uintptr_t>(mbi.AllocationBase);
        const uintptr_t bbase = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
        cache_private_remember(abase && abase <= bbase ? abase : bbase, reg_end);
        if (writable(mbi.Protect)) {
            size_t m = idx;
            while (m < w.size()) {
                uintptr_t w_lo = 0, w_hi = 0;
                if (!page_span(w[m], &w_lo, &w_hi) || w_lo < lo || w_hi > reg_end) break;
                if (guarded_copy(w[m].addr, w[m].bytes, w[m].n)) ++done, ++g_direct;
                else record_fail(w[m].addr);
                ++m;
            }
            return m;
        }
        uintptr_t c_lo = lo, c_hi = hi;
        size_t m = idx + 1;
        while (m < w.size()) {
            uintptr_t w_lo = 0, w_hi = 0;
            if (!page_span(w[m], &w_lo, &w_hi)) break;
            if (w_lo > c_hi) break;
            const uintptr_t next_hi = std::max(c_hi, w_hi);
            if (next_hi - c_lo > 16 * kPage || next_hi > reg_end) break;
            c_hi = next_hi;
            ++m;
        }
        DWORD old = 0;
        if (VirtualProtect(reinterpret_cast<void*>(c_lo), c_hi - c_lo, PAGE_READWRITE, &old)) {
            if (old != mbi.Protect) {
                DWORD dummy = 0;
                VirtualProtect(reinterpret_cast<void*>(c_lo), kPage, old, &dummy);
                if (c_hi - c_lo > kPage)
                    VirtualProtect(reinterpret_cast<void*>(c_lo + kPage), c_hi - c_lo - kPage, mbi.Protect, &dummy);
                slow_write_one(w[idx]);
                return idx + 1;
            }
            ++g_protect_calls;
            for (size_t q = idx; q < m; ++q) {
                if (guarded_copy(w[q].addr, w[q].bytes, w[q].n)) ++done, ++g_unprotected;
                else record_fail(w[q].addr);
            }
            DWORD dummy = 0;
            VirtualProtect(reinterpret_cast<void*>(c_lo), c_hi - c_lo, old, &dummy);
        } else {
            record_fail(w[idx].addr);
        }
        return m;
    };

    size_t i = 0;
    while (i < w.size()) {
        uintptr_t lo = 0, hi = 0;
        if (!page_span(w[i], &lo, &hi)) {
            record_fail(w[i].addr);
            ++i;
            continue;
        }
        bool live_vad = false;
        uintptr_t priv_end = private_span_end(lo, hi, &live_vad);
        if (!priv_end && live_vad) {
            slow_write_one(w[i]);
            ++i;
            continue;
        }

        const size_t count = (hi - lo) / kPage;  // 1 or 2
        DWORD prot[2]{};
        bool shared[2]{};
        const auto ps = kiln::pages::query_pages_prot(lo, count, prot, shared, /*allow_touch=*/true);
        if (ps == kiln::pages::PageProtStatus::unsupported) {
            i = vq_cluster_step(i);
            continue;
        }
        if (ps == kiln::pages::PageProtStatus::invalid) {
            slow_write_one(w[i]);
            ++i;
            continue;
        }

        // On systems with QueryWorkingSetEx but without QueryVirtualMemoryInformation, populate the private-allocation
        // cache once per allocation so cluster 0 still clusters all its writes together without splitting.
        if (!priv_end) {
            bool cached_ok = true;
            for (size_t p = 0; p < count; ++p) {
                MEMORY_BASIC_INFORMATION mbi{};
                const uintptr_t pg = lo + p * kPage;
                if (!VirtualQuery(reinterpret_cast<void*>(pg), &mbi, sizeof mbi) || mbi.State != MEM_COMMIT ||
                    mbi.Type != MEM_PRIVATE || (!writable(mbi.Protect) && !plain_readonly(mbi.Protect))) {
                    cached_ok = false;
                    break;
                }
                const uintptr_t abase = reinterpret_cast<uintptr_t>(mbi.AllocationBase);
                const uintptr_t bbase = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
                cache_private_remember(abase && abase <= bbase ? abase : bbase, bbase + mbi.RegionSize);
            }
            if (cached_ok) priv_end = cached_private_end(lo, hi);
        }
        if (!priv_end || (!live_vad && (shared[0] || (count == 2 && shared[1])))) {
            slow_write_one(w[i]);
            ++i;
            continue;
        }

        // Fast path 1: all pages of w[i] are live committed private writable memory.
        if (writable(prot[0]) && (count == 1 || writable(prot[1]))) {
            size_t m = i;
            while (m < w.size()) {
                uintptr_t w_lo = 0, w_hi = 0;
                if (!page_span(w[m], &w_lo, &w_hi) || w_lo < lo || w_hi > hi) break;
                if (guarded_copy(w[m].addr, w[m].bytes, w[m].n)) ++done, ++g_direct;
                else record_fail(w[m].addr);
                ++m;
            }
            i = m;
            continue;
        }

        // Fast path 2: all pages of w[i] are live committed private PAGE_READONLY (matching protection).
        // Group neighbouring writes into small clusters (at most 16 pages, only pages that hold a write) and unlock
        // each cluster with one VirtualProtect pair, restoring protection unconditionally.
        if (plain_readonly(prot[0]) && (count == 1 || prot[1] == prot[0])) {
            uintptr_t c_lo = lo, c_hi = hi;
            size_t m = i + 1;
            while (m < w.size()) {
                uintptr_t w_lo = 0, w_hi = 0;
                if (!page_span(w[m], &w_lo, &w_hi)) break;
                if (w_lo > c_hi) break;  // never touch an empty page between writes
                const uintptr_t next_hi = std::max(c_hi, w_hi);
                if (next_hi - c_lo > 16 * kPage || next_hi > priv_end) break;
                c_hi = next_hi;
                ++m;
            }
            const size_t num_pages = (c_hi - c_lo) / kPage;
            if (num_pages > count) {
                std::array<DWORD, 16> c_prot{};
                std::array<bool, 16> c_shared{};
                size_t ok_pages = count;
                const auto cps = kiln::pages::query_pages_prot(c_lo, num_pages, c_prot.data(), c_shared.data(), /*allow_touch=*/true);
                if (cps == kiln::pages::PageProtStatus::unsupported) {
                    i = vq_cluster_step(i);
                    continue;
                }
                if (cps == kiln::pages::PageProtStatus::ok) {
                    ok_pages = 0;
                    while (ok_pages < num_pages && c_prot[ok_pages] == prot[0] && (live_vad || !c_shared[ok_pages]))
                        ++ok_pages;
                }
                if (ok_pages < num_pages) {
                    if (ok_pages < count) {
                        slow_write_one(w[i]);
                        ++i;
                        continue;
                    }
                    c_hi = c_lo + ok_pages * kPage;
                    while (m > i + 1) {
                        uintptr_t w_lo = 0, w_hi = 0;
                        if (page_span(w[m - 1], &w_lo, &w_hi) && w_hi <= c_hi) break;
                        --m;
                    }
                }
            }
            DWORD old = 0;
            if (VirtualProtect(reinterpret_cast<void*>(c_lo), c_hi - c_lo, PAGE_READWRITE, &old)) {
                if (old != prot[0]) {
                    // Page c_lo changed protection concurrently between QueryWorkingSetEx and VirtualProtect.
                    DWORD dummy = 0;
                    VirtualProtect(reinterpret_cast<void*>(c_lo), kPage, old, &dummy);
                    if (c_hi - c_lo > kPage)
                        VirtualProtect(reinterpret_cast<void*>(c_lo + kPage), c_hi - c_lo - kPage, prot[0], &dummy);
                    slow_write_one(w[i]);
                    ++i;
                    continue;
                }
                ++g_protect_calls;
                for (size_t q = i; q < m; ++q) {
                    if (guarded_copy(w[q].addr, w[q].bytes, w[q].n)) ++done, ++g_unprotected;
                    else record_fail(w[q].addr);
                }
                DWORD dummy = 0;
                VirtualProtect(reinterpret_cast<void*>(c_lo), c_hi - c_lo, old, &dummy);
            } else {
                record_fail(w[i].addr);
            }
            i = m;
            continue;
        }

        // Mixed straddling write (e.g. RW + RO) or refused private protection (e.g. PAGE_EXECUTE_READ).
        slow_write_one(w[i]);
        ++i;
    }
    return done;
}

// The guards' code bytes (store.cpp: the stack and level guards) go through kiln.internal.hooks v2 patch_code, so
// hosted ShroudForge reads them as Kiln's own change (guard_code.h, tested in tests/guard_code_test.cpp).
namespace {
guard_code::State g_code;

const KilnHooksInternalApi* code_patcher() {
    if (!g_api) return nullptr;
    return guard_code::usable(static_cast<const KilnHooksInternalApi*>(
        g_api->service(KilnStr{KILN_HOOKS_INTERNAL_SERVICE, sizeof(KILN_HOOKS_INTERNAL_SERVICE) - 1}, 2)));
}

bool write_code_byte(uintptr_t address, uint8_t value) {
    DWORD old = 0;
    if (!VirtualProtect(reinterpret_cast<void*>(address), 1, PAGE_EXECUTE_READWRITE, &old)) return false;
    const bool ok = guarded_copy(address, &value, 1);
    DWORD dummy = 0;
    VirtualProtect(reinterpret_cast<void*>(address), 1, old, &dummy);
    FlushInstructionCache(GetCurrentProcess(), reinterpret_cast<void*>(address), 1);
    return ok;
}
}  // namespace

bool patch_code_byte(uintptr_t address, uint8_t expect, uint8_t value) {
    return guard_code::patch_byte(
        g_code, code_patcher(), g_owner, address, expect, value, [](uintptr_t at, uint8_t& v) { return rdv(at, v); },
        write_code_byte, [](const char* text) { LOGW("%s", text); });
}

// ---- target allocation: chunks of 256 KB within reach of the data they point into (the policy: nearmem.cpp) ----
namespace {
std::mutex g_alloc_mu;

nearmem::NearMemory& near_memory() {
    static nearmem::WinSpace space;
    static nearmem::NearMemory memory(space, nearmem::Config{}, [](int level, const std::string& text) {
        if (level) LOGW("%s", text.c_str());
        else LOGI("%s", text.c_str());
    });
    return memory;
}
}  // namespace

void near_alloc_boot() {
    std::lock_guard lock(g_alloc_mu);
    near_memory().boot();
}

void* near_alloc(uintptr_t target, size_t n) {
    PhaseTimer pt(PH_NEAR_ALLOC);
    std::lock_guard lock(g_alloc_mu);
    return reinterpret_cast<void*>(near_memory().alloc(target, n));
}

void* near_alloc_between(uintptr_t target, uintptr_t lo, uintptr_t hi, size_t n) {
    PhaseTimer pt(PH_NEAR_ALLOC);
    std::lock_guard lock(g_alloc_mu);
    return reinterpret_cast<void*>(near_memory().alloc_between(target, lo, hi, n));
}

void near_alloc_add(uintptr_t base, size_t size) {
    std::lock_guard lock(g_alloc_mu);
    near_memory().add(base, size);
}

std::string near_alloc_report() {
    std::lock_guard lock(g_alloc_mu);
    return near_memory().report();
}

}  // namespace kc
