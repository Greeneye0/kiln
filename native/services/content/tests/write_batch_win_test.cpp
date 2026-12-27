// SPDX-License-Identifier: MIT
// Real-Windows benchmark and safety test for kiln.content's write_batch (native/services/content/game.cpp).
// Modes:
//   bench  1.5 GB private read-only allocation (all pages touched, regions matching the game's items/loot/recipes layout):
//          VirtualQuery / VirtualProtect / QueryWorkingSetEx / QueryVirtualMemoryInformation micro-timings,
//          (a) 1,000 batches of 1 write across the 422 MB loot region,
//          (b) 1 batch of 2,347 writes in 766 clusters across the 343 MB items region (single-threaded and with 15 reader threads).
//   test   Safety and parity checks on real Windows pages: RW, private RO, clustering, untouched gap pages, trimmed WS,
//          demand-zero private RO, unmapped, reserved, guard pages (guard kept), no-access, image pages (.text/.rdata/
//          dirtied .data), mapped file views (RO & RW), freed mid-sequence, dirtied CoW view at a freed address,
//          straddling writes (RO+RO, RW+RW, RO+RW, RW+RO, RO+GUARD, RW+GUARD, RO+NOACCESS, RO+FREE), write_stats()
//          counters, and a concurrent reader thread.
#include <windows.h>
#include <psapi.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "../content.h"
#ifndef KILN_WRITE_BATCH_BEFORE
#include "../../../core/src/private_pages.h"
#endif

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
void logf(int, const char*, ...) {}
PhaseTimer::PhaseTimer(Phase p) : p_(p), outer_(PH_COUNT), t0_(0) {}
PhaseTimer::~PhaseTimer() = default;
}  // namespace kc

namespace {

using Clock = std::chrono::steady_clock;

double elapsed_ms(Clock::time_point t0) {
    return std::chrono::duration<double, std::milli>(Clock::now() - t0).count();
}

int g_checks = 0, g_failures = 0;
void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::printf("FAIL %s\n", what);
        std::fflush(stdout);
    }
}

bool is_guard(const void* p) {
    MEMORY_BASIC_INFORMATION mbi{};
    return VirtualQuery(p, &mbi, sizeof mbi) && (mbi.Protect & PAGE_GUARD) != 0;
}

DWORD page_protect(const void* p) {
    MEMORY_BASIC_INFORMATION mbi{};
    return VirtualQuery(p, &mbi, sizeof mbi) ? mbi.Protect : 0;
}

std::vector<kc::Write> build_items_batch(uint8_t* block, size_t items_off, size_t region0_end, size_t page, uint32_t tag_base) {
    constexpr size_t kClusters = 766;
    constexpr size_t kWrites = 2347;
    constexpr size_t kMB = size_t{1} << 20;
    const size_t span = (region0_end - items_off) - 2 * kMB;
    const size_t stride = (span / kClusters) & ~(page - 1);
    std::vector<kc::Write> batch;
    batch.reserve(kWrites);
    size_t idx = 0;
    for (size_t c = 0; c < kClusters; ++c) {
        const size_t n_in = (c < (kWrites - 3 * kClusters)) ? 4 : 3;  // 49*4 + 717*3 = 2347
        const uintptr_t base = reinterpret_cast<uintptr_t>(block + items_off + c * stride);
        for (size_t r = 0; r < n_in; ++r) {
            kc::Write w{};
            w.addr = base + (r / 2) * page + 32 + (r % 2) * 64;  // 2 consecutive pages per cluster
            w.n = 4;
            const uint32_t val = tag_base + static_cast<uint32_t>(idx++);
            std::memcpy(w.bytes, &val, 4);
            batch.push_back(w);
        }
    }
    uint64_t rng = 0x123456789abcdef0ull;
    for (size_t i = batch.size(); i > 1; --i) {
        rng = rng * 6364136223846793005ull + 1442695040888963407ull;
        std::swap(batch[i - 1], batch[static_cast<size_t>(rng % i)]);
    }
    return batch;
}

int run_bench() {
    constexpr size_t kPage = 4096;
    constexpr size_t kMB = size_t{1} << 20;
    constexpr size_t kTotal = 1536 * kMB;  // 1.5 GB private allocation
    constexpr size_t kRegion0End = 490 * kMB;
    constexpr size_t kLootOff = 68 * kMB;
    constexpr size_t kItemsOff = 147 * kMB;
    constexpr size_t kRecipesOff = 464 * kMB + 512 * 1024;
    constexpr size_t kRegion1Start = kRegion0End + kPage;

    auto* const block = static_cast<uint8_t*>(VirtualAlloc(nullptr, kTotal, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!block) {
        std::printf("VirtualAlloc 1.5 GB failed (err %lu)\n", GetLastError());
        return 2;
    }

    const auto t_touch = Clock::now();
    for (size_t off = 0; off < kTotal; off += kPage) {
        const uint32_t tag = static_cast<uint32_t>((off >> 12) ^ 0xA55A1234u);
        std::memcpy(block + off, &tag, sizeof tag);
        block[off + 64] = static_cast<uint8_t>((off >> 12) & 0xFF);
    }
    const double touch_ms = elapsed_ms(t_touch);

    DWORD old = 0;
    if (!VirtualProtect(block, kRegion0End, PAGE_READONLY, &old) ||
        !VirtualProtect(block + kRegion1Start, kTotal - kRegion1Start, PAGE_READONLY, &old)) {
        std::printf("VirtualProtect setup failed (err %lu)\n", GetLastError());
        VirtualFree(block, 0, MEM_RELEASE);
        return 2;
    }

    auto print_region = [&](const char* name, size_t off) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(block + off, &mbi, sizeof mbi)) {
            std::printf("region %-8s: addr=%p prot=0x%lx type=0x%lx region=%.1f MB alloc=%p\n", name, block + off, mbi.Protect,
                        mbi.Type, static_cast<double>(mbi.RegionSize) / double(kMB), mbi.AllocationBase);
        }
    };
    std::printf("allocated %.1f MB private, touched all %zu pages in %.1f ms\n", static_cast<double>(kTotal) / double(kMB),
                kTotal / kPage, touch_ms);
    print_region("loot", kLootOff);
    print_region("items", kItemsOff);
    print_region("recipes", kRecipesOff);
    print_region("tail", kRegion1Start);

    // ---- Micro-benchmarks ----
    auto bench_vq = [&](const char* label, void* addr, int iters) {
        MEMORY_BASIC_INFORMATION mbi{};
        VirtualQuery(addr, &mbi, sizeof mbi);
        double min_ms = 1e9, max_ms = 0;
        const auto t0 = Clock::now();
        for (int i = 0; i < iters; ++i) {
            const auto s0 = Clock::now();
            VirtualQuery(static_cast<uint8_t*>(addr) + (i % 16) * kPage, &mbi, sizeof mbi);
            const double dt = elapsed_ms(s0);
            min_ms = std::min(min_ms, dt);
            max_ms = std::max(max_ms, dt);
        }
        const double total = elapsed_ms(t0);
        std::printf("micro %-42s: %7.3f ms/call (min %.3f, max %.3f, %d calls)\n", label, total / iters, min_ms, max_ms, iters);
    };
    bench_vq("VirtualQuery (343 MB ahead, items)", block + kItemsOff, 30);
    bench_vq("VirtualQuery (422 MB ahead, loot)", block + kLootOff, 30);
    bench_vq("VirtualQuery (1046 MB ahead, tail)", block + kRegion1Start, 15);

    auto bench_vp = [&](const char* label, void* addr, size_t len, int iters) {
        DWORD prev = 0, dummy = 0;
        const auto t0 = Clock::now();
        for (int i = 0; i < iters; ++i) {
            VirtualProtect(addr, len, PAGE_READWRITE, &prev);
            VirtualProtect(addr, len, prev, &dummy);
        }
        const double total = elapsed_ms(t0);
        std::printf("micro %-42s: %7.2f us/pair (%7.4f ms/pair, %d pairs)\n", label, (total * 1000.0) / iters, total / iters, iters);
    };
    bench_vp("VirtualProtect pair (1 page, RO->RW->RO)", block + kItemsOff, kPage, 1000);
    bench_vp("VirtualProtect pair (4 pages, RO->RW->RO)", block + kItemsOff, 4 * kPage, 1000);

#ifndef KILN_WRITE_BATCH_BEFORE
    {
        const uintptr_t p_items = reinterpret_cast<uintptr_t>(block + kItemsOff);
        const uintptr_t end0 = kiln::pages::private_allocation_end(p_items, p_items + kPage);
        const int iters = 1000;
        const auto t0 = Clock::now();
        for (int i = 0; i < iters; ++i) {
            const uintptr_t p = reinterpret_cast<uintptr_t>(block + kItemsOff + (i % 16) * kPage);
            kiln::pages::private_allocation_end(p, p + kPage);
        }
        const double ms = elapsed_ms(t0);
        std::printf("micro %-42s: %7.2f us/call (end=%p span=%.1f MB)\n",
                    "QueryVirtualMemoryInformation (1.5 GB)", (ms * 1000.0) / iters, reinterpret_cast<void*>(end0),
                    end0 > reinterpret_cast<uintptr_t>(block) ? static_cast<double>(end0 - reinterpret_cast<uintptr_t>(block)) / double(kMB) : 0.0);
        const uintptr_t img_end = kiln::pages::private_allocation_end(reinterpret_cast<uintptr_t>(&run_bench),
                                                                      reinterpret_cast<uintptr_t>(&run_bench) + 4);
        HANDLE hm = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, 4096, nullptr);
        void* mv = hm ? MapViewOfFile(hm, FILE_MAP_READ, 0, 0, 4096) : nullptr;
        const uintptr_t map_end = mv ? kiln::pages::private_allocation_end(reinterpret_cast<uintptr_t>(mv),
                                                                           reinterpret_cast<uintptr_t>(mv) + 4) : 1;
        if (mv) UnmapViewOfFile(mv);
        if (hm) CloseHandle(hm);
        void* fr = VirtualAlloc(nullptr, 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        VirtualFree(fr, 0, MEM_RELEASE);
        const uintptr_t free_end = kiln::pages::private_allocation_end(reinterpret_cast<uintptr_t>(fr),
                                                                       reinterpret_cast<uintptr_t>(fr) + 4);
        std::printf("probe private_allocation_end: priv=%d img=%d map=%d free=%d\n",
                    end0 != 0 ? 1 : 0, img_end != 0 ? 1 : 0, map_end != 0 ? 1 : 0, free_end != 0 ? 1 : 0);
    }
#endif

    // ---- Workload (a): 1,000 batches of one write across the 422 MB loot region ----
    {
        constexpr size_t kBatches = 1000;
        const size_t span = (kRegion0End - kLootOff) - 2 * kMB;
        const size_t stride = (span / kBatches) & ~(kPage - 1);
        const kc::WriteStats s0 = kc::write_stats();
        size_t total_done = 0;
        uintptr_t any_failed = 0;
        const auto t0 = Clock::now();
        for (size_t i = 0; i < kBatches; ++i) {
            std::vector<kc::Write> batch(1);
            batch[0].addr = reinterpret_cast<uintptr_t>(block + kLootOff + i * stride + 128);
            batch[0].n = 4;
            const uint32_t val = 0x55000000u + static_cast<uint32_t>(i);
            std::memcpy(batch[0].bytes, &val, 4);
            uintptr_t failed = 0;
            total_done += kc::write_batch(batch, &failed);
            if (failed && !any_failed) any_failed = failed;
        }
        const double ms = elapsed_ms(t0);
        const kc::WriteStats s1 = kc::write_stats();
        bool verify_ok = (total_done == kBatches && any_failed == 0);
        for (size_t i = 0; i < kBatches && verify_ok; ++i) {
            uint32_t got = 0;
            std::memcpy(&got, block + kLootOff + i * stride + 128, 4);
            if (got != 0x55000000u + static_cast<uint32_t>(i)) verify_ok = false;
        }
        const bool ro_ok = (page_protect(block + kLootOff) & 0xFF) == PAGE_READONLY &&
                           (page_protect(block + kLootOff + (kBatches - 1) * stride) & 0xFF) == PAGE_READONLY;
        std::printf("bench (a) 1000 single-write batches (422 MB loot)      : %8.2f ms total (%6.3f ms/batch) | done=%zu failed=0x%llx "
                    "direct=%llu unprot=%llu pairs=%llu refused=%llu verify=%d ro=%d\n",
                    ms, ms / kBatches, total_done, static_cast<unsigned long long>(any_failed),
                    static_cast<unsigned long long>(s1.direct - s0.direct),
                    static_cast<unsigned long long>(s1.unprotected - s0.unprotected),
                    static_cast<unsigned long long>(s1.protect_calls - s0.protect_calls),
                    static_cast<unsigned long long>(s1.refused - s0.refused), verify_ok ? 1 : 0, ro_ok ? 1 : 0);
        if (!verify_ok || !ro_ok) {
            VirtualFree(block, 0, MEM_RELEASE);
            return 1;
        }
    }

    // ---- Workload (b): 1 batch of 2,347 writes in 766 clusters across the 343 MB items region (1 thread) ----
    {
        std::vector<kc::Write> batch = build_items_batch(block, kItemsOff, kRegion0End, kPage, 0x77000000u);
        const kc::WriteStats s0 = kc::write_stats();
        uintptr_t failed = 0;
        const auto t0 = Clock::now();
        const size_t done = kc::write_batch(batch, &failed);
        const double ms = elapsed_ms(t0);
        const kc::WriteStats s1 = kc::write_stats();
        const uint64_t pairs = s1.protect_calls - s0.protect_calls;
        bool verify_ok = (done == 2347 && failed == 0 && pairs == 766);
        for (const auto& w : batch) {
            if (!verify_ok) break;
            if (std::memcmp(reinterpret_cast<const void*>(w.addr), w.bytes, w.n) != 0) verify_ok = false;
        }
        const bool ro_ok = (page_protect(block + kItemsOff) & 0xFF) == PAGE_READONLY;
        std::printf("bench (b) 2347 writes / 766 clusters (343 MB, 1t)      : %8.2f ms total (%6.3f ms/cluster) | done=%zu failed=0x%llx "
                    "direct=%llu unprot=%llu pairs=%llu refused=%llu verify=%d ro=%d\n",
                    ms, pairs ? ms / double(pairs) : 0.0, done, static_cast<unsigned long long>(failed),
                    static_cast<unsigned long long>(s1.direct - s0.direct),
                    static_cast<unsigned long long>(s1.unprotected - s0.unprotected),
                    static_cast<unsigned long long>(pairs),
                    static_cast<unsigned long long>(s1.refused - s0.refused), verify_ok ? 1 : 0, ro_ok ? 1 : 0);
        if (!verify_ok || !ro_ok) {
            VirtualFree(block, 0, MEM_RELEASE);
            return 1;
        }
    }

    // ---- Workload (b-mt): same 2,347 writes / 766 clusters while 15 reader threads continuously read the 343 MB region ----
    {
        std::atomic<bool> stop{false};
        std::atomic<int> ready{0};
        std::atomic<uint64_t> sink{0};
        std::vector<std::thread> workers;
        for (int t = 0; t < 15; ++t) {
            workers.emplace_back([&, t] {
                uint64_t acc = 0;
                size_t idx = static_cast<size_t>(t) * 1024;
                ready.fetch_add(1, std::memory_order_release);
                while (!stop.load(std::memory_order_relaxed)) {
                    acc += block[kItemsOff + ((idx * kPage) % (340 * kMB))];
                    ++idx;
                }
                sink.fetch_add(acc, std::memory_order_relaxed);
            });
        }
        while (ready.load(std::memory_order_acquire) < 15) std::this_thread::yield();
        std::this_thread::sleep_for(std::chrono::milliseconds(10));

        std::vector<kc::Write> batch = build_items_batch(block, kItemsOff, kRegion0End, kPage, 0x88000000u);
        const kc::WriteStats s0 = kc::write_stats();
        uintptr_t failed = 0;
        const auto t0 = Clock::now();
        const size_t done = kc::write_batch(batch, &failed);
        const double ms = elapsed_ms(t0);
        stop.store(true, std::memory_order_relaxed);
        for (auto& th : workers) th.join();

        const kc::WriteStats s1 = kc::write_stats();
        const uint64_t pairs = s1.protect_calls - s0.protect_calls;
        bool verify_ok = (done == 2347 && failed == 0 && pairs == 766);
        for (const auto& w : batch) {
            if (!verify_ok) break;
            if (std::memcmp(reinterpret_cast<const void*>(w.addr), w.bytes, w.n) != 0) verify_ok = false;
        }
        const bool ro_ok = (page_protect(block + kItemsOff) & 0xFF) == PAGE_READONLY;
        std::printf("bench (b-mt) 2347 writes / 766 clusters (343 MB, 15t)  : %8.2f ms total (%6.3f ms/cluster) | done=%zu failed=0x%llx "
                    "direct=%llu unprot=%llu pairs=%llu refused=%llu verify=%d ro=%d\n",
                    ms, pairs ? ms / double(pairs) : 0.0, done, static_cast<unsigned long long>(failed),
                    static_cast<unsigned long long>(s1.direct - s0.direct),
                    static_cast<unsigned long long>(s1.unprotected - s0.unprotected),
                    static_cast<unsigned long long>(pairs),
                    static_cast<unsigned long long>(s1.refused - s0.refused), verify_ok ? 1 : 0, ro_ok ? 1 : 0);
        if (!verify_ok || !ro_ok) {
            VirtualFree(block, 0, MEM_RELEASE);
            return 1;
        }
    }

    VirtualFree(block, 0, MEM_RELEASE);
    return 0;
}

kc::Write make_u32(uintptr_t addr, uint32_t v) {
    kc::Write w{};
    w.addr = addr;
    w.n = 4;
    std::memcpy(w.bytes, &v, 4);
    return w;
}

uint32_t read_u32(uintptr_t addr) {
    uint32_t v = 0;
    std::memcpy(&v, reinterpret_cast<const void*>(addr), 4);
    return v;
}

volatile uint32_t g_image_rw_global = 0xCAFE1234u;

int run_tests() {
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    const size_t page = si.dwPageSize ? si.dwPageSize : 4096;

    // 1. RW private pages: direct writes, no VirtualProtect calls
    {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        check(m != nullptr, "rw: alloc");
        if (m) {
            const auto s0 = kc::write_stats();
            std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 16), 0x11223344u),
                                      make_u32(reinterpret_cast<uintptr_t>(m + 2 * page + 8), 0x55667788u)};
            uintptr_t failed = 1;
            const size_t done = kc::write_batch(ws, &failed);
            const auto s1 = kc::write_stats();
            check(done == 2 && failed == 0 && read_u32(reinterpret_cast<uintptr_t>(m + 16)) == 0x11223344u &&
                      read_u32(reinterpret_cast<uintptr_t>(m + 2 * page + 8)) == 0x55667788u &&
                      s1.direct - s0.direct == 2 && s1.unprotected - s0.unprotected == 0 &&
                      s1.protect_calls - s0.protect_calls == 0 && s1.refused - s0.refused == 0,
                  "rw: direct writes and stats");
            VirtualFree(m, 0, MEM_RELEASE);
        }
    }

    // 2. Private RO pages: clustering (16-page cap, gap split, untouched gap page never touched)
    {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 24 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        check(m != nullptr, "ro: alloc 24 pages");
        if (m) {
            for (size_t i = 0; i < 24; ++i) m[i * page] = static_cast<uint8_t>(i + 1);
            DWORD old = 0;
            VirtualProtect(m, 24 * page, PAGE_READONLY, &old);
            // Make gap page 18 a guard page: writes on pages 0..16 and 19 must NEVER touch page 18!
            VirtualProtect(m + 18 * page, page, PAGE_READONLY | PAGE_GUARD, &old);
            const auto s0 = kc::write_stats();
            std::vector<kc::Write> ws;
            for (size_t i = 0; i <= 16; ++i)
                ws.push_back(make_u32(reinterpret_cast<uintptr_t>(m + i * page + 64), 0x100u + static_cast<uint32_t>(i)));
            ws.push_back(make_u32(reinterpret_cast<uintptr_t>(m + 19 * page + 64), 0x200u));
            uintptr_t failed = 1;
            const size_t done = kc::write_batch(ws, &failed);
            const auto s1 = kc::write_stats();
            check(done == 18 && failed == 0 && s1.unprotected - s0.unprotected == 18 && s1.protect_calls - s0.protect_calls == 3 &&
                      s1.direct - s0.direct == 0 && s1.refused - s0.refused == 0,
                  "ro: 16-page cluster cap, gap split, stats");
            check((page_protect(m) & 0xFF) == PAGE_READONLY && (page_protect(m + 16 * page) & 0xFF) == PAGE_READONLY &&
                      (page_protect(m + 19 * page) & 0xFF) == PAGE_READONLY && is_guard(m + 18 * page),
                  "ro: restored to PAGE_READONLY and untouched gap page 18 kept PAGE_GUARD");
            VirtualFree(m, 0, MEM_RELEASE);
        }
    }

    // 3. Trimmed working set and untouched demand-zero private RO pages: still land in 1 cluster and restore RO
    {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        check(m != nullptr, "trimmed: alloc 8 pages");
        if (m) {
            for (size_t i = 0; i < 8; ++i) m[i * page] = 0x77;
            DWORD old = 0;
            VirtualProtect(m, 8 * page, PAGE_READONLY, &old);
            EmptyWorkingSet(GetCurrentProcess());
            const auto s0 = kc::write_stats();
            std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 2 * page + 16), 0x31415926u),
                                      make_u32(reinterpret_cast<uintptr_t>(m + 3 * page + 16), 0x27182818u)};
            uintptr_t failed = 1;
            const size_t done = kc::write_batch(ws, &failed);
            const auto s1 = kc::write_stats();
            check(done == 2 && failed == 0 && read_u32(reinterpret_cast<uintptr_t>(m + 2 * page + 16)) == 0x31415926u &&
                      read_u32(reinterpret_cast<uintptr_t>(m + 3 * page + 16)) == 0x27182818u &&
                      s1.unprotected - s0.unprotected == 2 && s1.protect_calls - s0.protect_calls == 1 &&
                      (page_protect(m + 2 * page) & 0xFF) == PAGE_READONLY,
                  "trimmed: private RO writes land in 1 cluster and restore RO");
            VirtualFree(m, 0, MEM_RELEASE);
        }
        auto* dz = static_cast<uint8_t*>(VirtualAlloc(nullptr, 2 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READONLY));
        if (dz) {
            // Read one byte so the demand-zero RO page is resident (potentially shared zero page), then write.
            volatile uint8_t z = dz[0];
            (void)z;
            const auto s0 = kc::write_stats();
            std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(dz + 16), 0x13579BDFu)};
            uintptr_t failed = 1;
            const size_t done = kc::write_batch(ws, &failed);
            const auto s1 = kc::write_stats();
            check(done == 1 && failed == 0 && read_u32(reinterpret_cast<uintptr_t>(dz + 16)) == 0x13579BDFu &&
                      s1.unprotected - s0.unprotected == 1 && s1.protect_calls - s0.protect_calls == 1 &&
                      (page_protect(dz) & 0xFF) == PAGE_READONLY,
                  "demand-zero RO: private zero page lands and restores RO");
            VirtualFree(dz, 0, MEM_RELEASE);
        }
    }

    // 4. Unmapped (MEM_FREE) and MEM_RESERVE (uncommitted) pages
    {
        auto* unmapped = static_cast<uint8_t*>(VirtualAlloc(nullptr, page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        const auto uaddr = reinterpret_cast<uintptr_t>(unmapped);
        VirtualFree(unmapped, 0, MEM_RELEASE);
        const auto s0 = kc::write_stats();
        std::vector<kc::Write> ws{make_u32(uaddr + 16, 0x1234u)};
        uintptr_t failed = 0;
        const size_t done = kc::write_batch(ws, &failed);
        const auto s1 = kc::write_stats();
        check(done == 0 && failed == uaddr + 16 && s1.refused - s0.refused == 0, "unmapped: refused with failed set, not counted in refused");

        auto* reserved = static_cast<uint8_t*>(VirtualAlloc(nullptr, page, MEM_RESERVE, PAGE_READWRITE));
        if (reserved) {
            const auto raddr = reinterpret_cast<uintptr_t>(reserved);
            const auto rs0 = kc::write_stats();
            std::vector<kc::Write> rws{make_u32(raddr + 16, 0x1234u)};
            uintptr_t rfailed = 0;
            const size_t rdone = kc::write_batch(rws, &rfailed);
            const auto rs1 = kc::write_stats();
            check(rdone == 0 && rfailed == raddr + 16 && rs1.refused - rs0.refused == 0,
                  "reserved uncommitted: refused with failed set, not counted in refused");
            VirtualFree(reserved, 0, MEM_RELEASE);
        }
    }

    // 5. Guard pages (RO|GUARD, RW|GUARD), NOACCESS, and straddling cases inside a private allocation
    {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 10 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        check(m != nullptr, "guards: alloc 10 pages");
        if (m) {
            for (size_t i = 0; i < 10; ++i) m[i * page] = 0xAA;
            DWORD old = 0;
            VirtualProtect(m, 10 * page, PAGE_READONLY, &old);
            // Warm with a valid RO write on page 0.
            {
                std::vector<kc::Write> warm{make_u32(reinterpret_cast<uintptr_t>(m + 16), 0xCAFEBABEu)};
                uintptr_t f = 0;
                check(kc::write_batch(warm, &f) == 1 && f == 0, "guards: warm write on page 0");
            }
            VirtualProtect(m + 2 * page, page, PAGE_READONLY | PAGE_GUARD, &old);
            VirtualProtect(m + 4 * page, page, PAGE_READWRITE | PAGE_GUARD, &old);
            VirtualProtect(m + 6 * page, page, PAGE_NOACCESS, &old);
            VirtualProtect(m + 8 * page, page, PAGE_READWRITE, &old);  // page 7 RO, page 8 RW, page 9 RO

            // RO | GUARD
            {
                const auto s0 = kc::write_stats();
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 2 * page + 32), 0x1111u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 0 && f == reinterpret_cast<uintptr_t>(m + 2 * page + 32) && is_guard(m + 2 * page) &&
                          s1.refused - s0.refused == 1,
                      "guards: RO|GUARD refused, guard kept, refused counted");
                f = 0;
                check(kc::write_batch(ws, &f) == 0 && is_guard(m + 2 * page), "guards: RO|GUARD second call still refused");
            }

            // RW | GUARD
            {
                const auto s0 = kc::write_stats();
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 4 * page + 32), 0x2222u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 0 && f == reinterpret_cast<uintptr_t>(m + 4 * page + 32) && is_guard(m + 4 * page) &&
                          s1.refused - s0.refused == 1,
                      "guards: RW|GUARD refused, guard kept, refused counted");
                f = 0;
                check(kc::write_batch(ws, &f) == 0 && is_guard(m + 4 * page), "guards: RW|GUARD second call still refused");
            }

            // NOACCESS
            {
                const auto s0 = kc::write_stats();
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 6 * page + 32), 0x3333u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 0 && f == reinterpret_cast<uintptr_t>(m + 6 * page + 32) &&
                          (page_protect(m + 6 * page) & 0xFF) == PAGE_NOACCESS && s1.refused - s0.refused == 1,
                      "noaccess: refused, protection kept, refused counted");
            }

            // Cluster spanning pages 0, 1 (RO) immediately adjacent to page 2 (RO|GUARD) in the same batch:
            // pages 0 and 1 land, page 2 is refused with guard kept, pages 0 and 1 restored to RO.
            {
                const auto s0 = kc::write_stats();
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 0 * page + 48), 0xAAA1u),
                                          make_u32(reinterpret_cast<uintptr_t>(m + 1 * page + 48), 0xAAA2u),
                                          make_u32(reinterpret_cast<uintptr_t>(m + 2 * page + 48), 0xAAA3u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 2 && f == reinterpret_cast<uintptr_t>(m + 2 * page + 48) &&
                          read_u32(reinterpret_cast<uintptr_t>(m + 0 * page + 48)) == 0xAAA1u &&
                          read_u32(reinterpret_cast<uintptr_t>(m + 1 * page + 48)) == 0xAAA2u &&
                          is_guard(m + 2 * page) && (page_protect(m) & 0xFF) == PAGE_READONLY &&
                          (page_protect(m + page) & 0xFF) == PAGE_READONLY && s1.refused - s0.refused == 1,
                      "cluster adjacent to guard: RO pages land, guard refused and kept");
            }

            // Straddling: RO (page 1) into RO|GUARD (page 2)
            {
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 2 * page - 2), 0x5555u)};
                uintptr_t f = 0;
                check(kc::write_batch(ws, &f) == 0 && f == reinterpret_cast<uintptr_t>(m + 2 * page - 2) &&
                          is_guard(m + 2 * page) && (page_protect(m + 1 * page) & 0xFF) == PAGE_READONLY,
                      "straddle: RO into RO|GUARD refused, guard & RO kept");
            }
            // Straddling: RO (page 5) into NOACCESS (page 6)
            {
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 6 * page - 2), 0x6666u)};
                uintptr_t f = 0;
                check(kc::write_batch(ws, &f) == 0 && f == reinterpret_cast<uintptr_t>(m + 6 * page - 2) &&
                          (page_protect(m + 5 * page) & 0xFF) == PAGE_READONLY &&
                          (page_protect(m + 6 * page) & 0xFF) == PAGE_NOACCESS,
                      "straddle: RO into NOACCESS refused, protections kept");
            }
            // Ends need not be sorted. A short write following a straddle on the same page
            // must not hide the forbidden second page when truncating a cluster.
            {
                const uintptr_t end = reinterpret_cast<uintptr_t>(m + 6 * page);
                std::vector<kc::Write> ws{make_u32(end - 64, 1), make_u32(end - 8, 2), make_u32(end - 4, 3)};
                ws[1].n = 16;
                const auto s0 = kc::write_stats();
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 2 && f == end - 8 && read_u32(end - 64) == 1 && read_u32(end - 8) == 0 &&
                          read_u32(end - 4) == 3 && s1.refused - s0.refused == 1 && s1.unprotected - s0.unprotected == 2 &&
                          page_protect(m + 5 * page) == PAGE_READONLY && page_protect(m + 6 * page) == PAGE_NOACCESS,
                      "cluster: shorter write after a straddle cannot smuggle a forbidden page into a copy");
            }
            // Straddling: RO (page 0) into RO (page 1)
            {
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 1 * page - 2), 0x778899AAu)};
                uintptr_t f = 0;
                check(kc::write_batch(ws, &f) == 1 && f == 0 &&
                          read_u32(reinterpret_cast<uintptr_t>(m + 1 * page - 2)) == 0x778899AAu &&
                          (page_protect(m) & 0xFF) == PAGE_READONLY && (page_protect(m + page) & 0xFF) == PAGE_READONLY,
                      "straddle: RO into RO succeeds and restores both");
            }
            // Straddling: RO (page 7) into RW (page 8), and RW (page 8) into RO (page 9)
            {
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(m + 8 * page - 2), 0x11223344u),
                                          make_u32(reinterpret_cast<uintptr_t>(m + 9 * page - 2), 0x55667788u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                check(done == 1 && f == ws[1].addr &&
                          read_u32(ws[0].addr) == 0x11223344u && read_u32(ws[1].addr) == 0x00AA0000u &&
                          (page_protect(m + 7 * page) & 0xFF) == PAGE_READONLY &&
                          (page_protect(m + 8 * page) & 0xFF) == PAGE_READWRITE &&
                          (page_protect(m + 9 * page) & 0xFF) == PAGE_READONLY,
                      "straddle: RO+RW lands, RW+RO fails untouched, each page keeps its own protection");
            }
            // Straddling: RO (page 9) into uncommitted (decommitted page after reservation)
            {
                auto* r2 = static_cast<uint8_t*>(VirtualAlloc(nullptr, 2 * page, MEM_RESERVE, PAGE_READWRITE));
                if (r2) {
                    VirtualAlloc(r2, page, MEM_COMMIT, PAGE_READWRITE);
                    r2[0] = 0x11;
                    VirtualProtect(r2, page, PAGE_READONLY, &old);
                    const auto s0 = kc::write_stats();
                    std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(r2 + page - 2), 0x99887766u)};
                    uintptr_t f = 0;
                    const size_t done = kc::write_batch(ws, &f);
                    const auto s1 = kc::write_stats();
                    check(done == 0 && f == reinterpret_cast<uintptr_t>(r2 + page - 2) &&
                              s1.refused - s0.refused == 0 && (page_protect(r2) & 0xFF) == PAGE_READONLY,
                          "straddle: RO into MEM_RESERVE refused, RO kept, not counted in refused");
                    VirtualFree(r2, 0, MEM_RELEASE);
                }
            }
            VirtualFree(m, 0, MEM_RELEASE);
        }
    }

    // A batch may span adjacent allocations, but one edit must never unlock a second region.
    {
        const size_t span = si.dwAllocationGranularity;
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 2 * span, MEM_RESERVE, PAGE_NOACCESS));
        if (m) VirtualFree(m, 0, MEM_RELEASE);
        auto* a = m ? VirtualAlloc(m, span, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) : nullptr;
        auto* b = a ? VirtualAlloc(m + span, span, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) : nullptr;
        check(a && b, "adjacent private allocations");
        if (a && b) {
            const auto edge = reinterpret_cast<uintptr_t>(b);
            DWORD old = 0;
            VirtualProtect(a, span, PAGE_READONLY, &old);
            VirtualProtect(b, span, PAGE_READONLY, &old);
            std::vector<kc::Write> ws{make_u32(edge + 16, 3), make_u32(edge - 2, 0x11223344u), make_u32(edge - 16, 1)};
            uintptr_t failed = 0;
            const auto s0 = kc::write_stats();
            const size_t done = kc::write_batch(ws, &failed);
            const auto s1 = kc::write_stats();
            check(done == 2 && failed == edge - 2 && read_u32(edge - 2) == 0 && read_u32(edge - 16) == 1 &&
                      read_u32(edge + 16) == 3 && s1.unprotected - s0.unprotected == 2 && s1.direct == s0.direct &&
                      s1.protect_calls - s0.protect_calls == 2 && s1.refused == s0.refused &&
                      page_protect(m + span - page) == PAGE_READONLY && page_protect(b) == PAGE_READONLY,
                  "adjacent RO allocations: independent writes land, straddling edit fails without changing either");
            VirtualProtect(b, span, PAGE_READWRITE, &old);
            ws = {make_u32(edge - 2, 0x55667788u)};
            check(kc::write_batch(ws, &failed) == 1 && !failed && read_u32(edge - 2) == 0x55667788u &&
                      page_protect(m + span - page) == PAGE_READONLY && page_protect(b) == PAGE_READWRITE,
                  "adjacent RO and RW allocations: only the first page needs unlocking");
        }
        if (b) VirtualFree(b, 0, MEM_RELEASE);
        if (a) VirtualFree(a, 0, MEM_RELEASE);
    }

    // 6. Only already writable image and executable pages can take direct writes.
    {
        static const uint32_t kConstData = 0xDEADBEEFu;
        // Dirty the image .data page so its working-set PTE is RW and unshared (copy-on-write split).
        g_image_rw_global = 0xCAFE1234u;
        const auto s0 = kc::write_stats();
        std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(&run_tests), 0x90909090u),
                                  make_u32(reinterpret_cast<uintptr_t>(&kConstData), 0x12345678u),
                                  make_u32(reinterpret_cast<uintptr_t>(&g_image_rw_global), 0x00000001u)};
        uintptr_t f = 0;
        const size_t done = kc::write_batch(ws, &f);
        const auto s1 = kc::write_stats();
        check(done == 1 && f == std::min(reinterpret_cast<uintptr_t>(&run_tests), reinterpret_cast<uintptr_t>(&kConstData)) &&
                  s1.refused - s0.refused == 2 && s1.direct - s0.direct == 1 && s1.protect_calls == s0.protect_calls &&
                  kConstData == 0xDEADBEEFu && g_image_rw_global == 1,
              "image: .text and .rdata refused, writable .data written directly");

        auto* rwx = static_cast<uint8_t*>(VirtualAlloc(nullptr, page, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE));
        if (rwx) {
            const uint32_t orig = 0x42424242u;
            std::memcpy(rwx + 16, &orig, 4);
            const auto rs0 = kc::write_stats();
            std::vector<kc::Write> rws{make_u32(reinterpret_cast<uintptr_t>(rwx + 16), 0x99999999u)};
            uintptr_t rf = 0;
            const size_t rdone = kc::write_batch(rws, &rf);
            const auto rs1 = kc::write_stats();
            check(rdone == 1 && rf == 0 && rs1.refused == rs0.refused && rs1.direct - rs0.direct == 1 &&
                      rs1.protect_calls == rs0.protect_calls && page_protect(rwx) == PAGE_EXECUTE_READWRITE &&
                      read_u32(reinterpret_cast<uintptr_t>(rwx + 16)) == 0x99999999u,
                  "private RWX: written directly without reprotecting");
            DWORD old = 0;
            VirtualProtect(rwx, page, PAGE_EXECUTE_READ, &old);
            rws[0] = make_u32(reinterpret_cast<uintptr_t>(rwx + 16), orig);
            check(kc::write_batch(rws, &rf) == 0 && rf == rws[0].addr && kc::write_stats().refused - rs1.refused == 1 &&
                      page_protect(rwx) == PAGE_EXECUTE_READ && read_u32(rws[0].addr) == 0x99999999u,
                  "private RX: never unlocked");
            VirtualFree(rwx, 0, MEM_RELEASE);
        }
    }

    // 7. Mapped views keep their protections. Writable views still take direct writes.
    {
        HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, static_cast<DWORD>(page), nullptr);
        if (mapping) {
            auto* ro_view = static_cast<uint8_t*>(MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, page));
            if (ro_view) {
                const auto s0 = kc::write_stats();
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(ro_view + 16), 0x11223344u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 0 && f == reinterpret_cast<uintptr_t>(ro_view + 16) && s1.refused - s0.refused == 1,
                      "mapped: RO file view refused");
                UnmapViewOfFile(ro_view);
            }
            auto* rw_view = static_cast<uint8_t*>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, page));
            if (rw_view) {
                rw_view[16] = 0x55;
                const auto s0 = kc::write_stats();
                std::vector<kc::Write> ws{make_u32(reinterpret_cast<uintptr_t>(rw_view + 16), 0x11223344u)};
                uintptr_t f = 0;
                const size_t done = kc::write_batch(ws, &f);
                const auto s1 = kc::write_stats();
                check(done == 1 && f == 0 && s1.refused == s0.refused && s1.direct - s0.direct == 1 &&
                          s1.protect_calls == s0.protect_calls && read_u32(ws[0].addr) == 0x11223344u,
                      "mapped: RW file view written directly");
                UnmapViewOfFile(rw_view);
            }
            CloseHandle(mapping);
        }
    }

    // 8. Freed in the middle + exact address reused by a dirtied copy-on-write file mapping
    {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 16 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        if (m) {
            for (size_t i = 0; i < 16; ++i) m[i * page] = 0x33;
            DWORD old = 0;
            VirtualProtect(m, 16 * page, PAGE_READONLY, &old);
            const auto mid = reinterpret_cast<uintptr_t>(m + 8 * page + 64);
            std::vector<kc::Write> ws{make_u32(mid, 0xABCDEF01u)};
            uintptr_t f = 0;
            check(kc::write_batch(ws, &f) == 1 && f == 0, "freed: initial RO write succeeds");
            HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0,
                                                static_cast<DWORD>(16 * page), nullptr);
            VirtualFree(m, 0, MEM_RELEASE);
            f = 0;
            check(kc::write_batch(ws, &f) == 0 && f == mid, "freed: write to middle of freed allocation refused");
            if (mapping) {
                auto* cow = static_cast<uint8_t*>(MapViewOfFileEx(mapping, FILE_MAP_COPY, 0, 0, 16 * page, m));
                check(cow != nullptr, "reused freed address: mapped a CoW view at the same address");
                if (cow) {
                    // Dirty page 8 so the CoW view's working-set PTE becomes RW and unshared while the VAD is MEM_MAPPED.
                    cow[8 * page + 64] = 0x19;
                    const auto s0 = kc::write_stats();
                    f = 0;
                    const size_t done = kc::write_batch(ws, &f);
                    const auto s1 = kc::write_stats();
                    check(done == 1 && f == 0 && s1.direct - s0.direct == 1 && s1.refused == s0.refused &&
                              s1.protect_calls == s0.protect_calls && read_u32(mid) == 0xABCDEF01u,
                          "reused freed address: dirtied CoW view written directly");
                    VirtualProtect(cow, 16 * page, PAGE_READONLY, &old);
                    ws[0] = make_u32(mid, 0x5678u);
                    check(kc::write_batch(ws, &f) == 0 && f == mid && kc::write_stats().refused - s1.refused == 1 &&
                              page_protect(cow + 8 * page) == PAGE_READONLY && read_u32(mid) == 0xABCDEF01u,
                          "reused freed address: RO mapped page never unlocked as private");
                    UnmapViewOfFile(cow);
                }
                CloseHandle(mapping);
            }
        }
    }

    // 9. Concurrent reader thread continuously reading the same RO pages during write_batch
    {
        constexpr size_t kPages = 32;
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, kPages * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        if (m) {
            for (size_t i = 0; i < kPages; ++i) {
                const uint32_t init = 0x10000000u + static_cast<uint32_t>(i);
                std::memcpy(m + i * page + 64, &init, 4);
            }
            DWORD old = 0;
            VirtualProtect(m, kPages * page, PAGE_READONLY, &old);

            std::atomic<bool> started{false};
            std::atomic<bool> stop{false};
            std::atomic<uint64_t> reads{0};
            std::atomic<uint64_t> bad{0};
            std::thread reader([&] {
                started.store(true, std::memory_order_release);
                while (!stop.load(std::memory_order_relaxed)) {
                    for (size_t i = 0; i < kPages; ++i) {
                        uint32_t v = 0;
                        if (!kc::rd(reinterpret_cast<uintptr_t>(m + i * page + 64), &v, 4)) {
                            bad.fetch_add(1, std::memory_order_relaxed);
                        } else if ((v & 0xFFFF0000u) != 0x10000000u && (v & 0xFFFF0000u) != 0x20000000u) {
                            bad.fetch_add(1, std::memory_order_relaxed);
                        }
                        reads.fetch_add(1, std::memory_order_relaxed);
                    }
                }
            });
            while (!started.load(std::memory_order_acquire)) std::this_thread::yield();

            bool all_ok = true;
            for (uint32_t round = 0; round < 50; ++round) {
                std::vector<kc::Write> ws;
                ws.reserve(kPages);
                const uint32_t base_v = (round & 1) ? 0x10000000u : 0x20000000u;
                for (size_t i = 0; i < kPages; ++i)
                    ws.push_back(make_u32(reinterpret_cast<uintptr_t>(m + i * page + 64), base_v + static_cast<uint32_t>(i)));
                uintptr_t f = 0;
                if (kc::write_batch(ws, &f) != kPages || f != 0) all_ok = false;
            }
            stop.store(true, std::memory_order_relaxed);
            reader.join();
            bool ro_restored = true;
            for (size_t i = 0; i < kPages; ++i)
                if ((page_protect(m + i * page) & 0xFF) != PAGE_READONLY) ro_restored = false;
            check(all_ok && ro_restored && bad.load() == 0 && reads.load() > 0,
                  "concurrent reader: zero faults/torn reads during 50 RO batches and RO restored");
            VirtualFree(m, 0, MEM_RELEASE);
        }
    }

    // The UI and world can write disjoint bytes in overlapping clusters. Neither can borrow
    // the other's temporary RW protection, or restore RO while the other is still copying.
    {
        auto* m = static_cast<uint8_t*>(VirtualAlloc(nullptr, 3 * page, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        check(m != nullptr, "two writers: alloc");
        if (m) {
            std::memset(m, 0, 3 * page);
            DWORD old = 0;
            VirtualProtect(m, 3 * page, PAGE_READONLY, &old);
            constexpr size_t rounds = 300, per_page = 128;
            std::atomic<int> ready{0};
            std::atomic<bool> ok{true};
            auto writer = [&](size_t side) {
                std::vector<kc::Write> writes;
                for (size_t i = 0; i < 2; ++i)
                    for (size_t j = 0; j < per_page; ++j)
                        writes.push_back(make_u32(reinterpret_cast<uintptr_t>(m + (i + side) * page + 8 * j + 4 * side),
                                                  static_cast<uint32_t>(side + 1)));
                ++ready;
                while (ready.load() != 2) std::this_thread::yield();
                for (size_t i = 0; i < rounds; ++i) {
                    uintptr_t failed = 0;
                    if (kc::write_batch(writes, &failed) != writes.size() || failed) ok = false;
                }
            };
            const auto s0 = kc::write_stats();
            std::thread other(writer, 1);
            writer(0);
            other.join();
            const auto s1 = kc::write_stats();
            check(ok && s1.direct == s0.direct && s1.unprotected - s0.unprotected == 4 * rounds * per_page &&
                      s1.protect_calls - s0.protect_calls == 2 * rounds && s1.refused == s0.refused &&
                      page_protect(m) == PAGE_READONLY && page_protect(m + page) == PAGE_READONLY &&
                      page_protect(m + 2 * page) == PAGE_READONLY && read_u32(reinterpret_cast<uintptr_t>(m + page)) == 1 &&
                      read_u32(reinterpret_cast<uintptr_t>(m + page + 4)) == 2,
                  "two writers: overlapping clusters finish every write under their own protection and restore RO");
            VirtualFree(m, 0, MEM_RELEASE);
        }
    }

    std::printf("write_batch_win_test: %d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}

}  // namespace

int main(int argc, char** argv) {
    const std::string mode = argc > 1 ? argv[1] : "test";
    if (mode == "bench") return run_bench();
    if (mode == "test") return run_tests();
    if (mode == "both") {
        const int r1 = run_bench();
        const int r2 = run_tests();
        return r1 ? r1 : r2;
    }
    std::printf("usage: write-batch-win [bench|test|both]\n");
    return 2;
}
