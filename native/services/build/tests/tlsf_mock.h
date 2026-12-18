// SPDX-License-Identifier: MIT
// The host tests' TLSF 3.1 mock (voxel_store_dynamic_test.cpp, water_store_dynamic_test.cpp): a multi-pool allocator with
// the game's 8-byte block header, the 0x110-byte TlsfAllocator layout, the offsets for it, and the engine's Ops over
// mmap. The includer defines CHECK(cond) first.
#pragma once

#include <sys/mman.h>

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <thread>
#include <unordered_map>

#include "../voxel_store_dynamic.h"

namespace kb_tlsf_mock {
using namespace kb::vstore_dyn;

// Minimal faithful multi-pool TLSF 3.1-compatible allocator mock:
//   - Stores exact TLSF 3.1 8-byte block header right before payload ([ptr - 8] = size | busy_bits),
//     matching Enshrouded's tlsf_block_size(ptr) == (*(uint64_t*)(ptr - 8)) & ~3ULL!
//   - Supports multiple arbitrary non-contiguous pools added via mock_tlsf_add_pool.
//   - Coalesces adjacent free blocks within each pool; pool-agnostic mock_tlsf_free.
struct MockTlsfBlock {
    uint64_t prev_phys_unused;
    uint64_t size_and_flags;  // bit 0 = FREE, bit 1 = PREV_FREE; size = size_and_flags & ~3ULL
    MockTlsfBlock* next_free;
    MockTlsfBlock* prev_free;
};

constexpr uint64_t kBlockFreeBit = 1ULL;
constexpr uint64_t kBlockPrevFreeBit = 2ULL;
constexpr uint64_t kBlockMinSize = 32ULL;

struct MockTlsfControl {
    MockTlsfBlock* free_head = nullptr;

    static void* block_to_ptr(MockTlsfBlock* b) noexcept {
        return reinterpret_cast<uint8_t*>(b) + 16;  // [ptr - 8] == &b->size_and_flags!
    }
    static MockTlsfBlock* ptr_to_block(void* p) noexcept {
        return reinterpret_cast<MockTlsfBlock*>(static_cast<uint8_t*>(p) - 16);
    }
    static uint64_t block_size(const MockTlsfBlock* b) noexcept { return b->size_and_flags & ~3ULL; }
    static bool is_free(const MockTlsfBlock* b) noexcept { return (b->size_and_flags & kBlockFreeBit) != 0; }
    static MockTlsfBlock* next_phys(MockTlsfBlock* b) noexcept {
        return reinterpret_cast<MockTlsfBlock*>(reinterpret_cast<uint8_t*>(block_to_ptr(b)) + block_size(b) - 8);
    }

    void list_insert(MockTlsfBlock* b) noexcept {
        b->size_and_flags |= kBlockFreeBit;
        b->prev_free = nullptr;
        b->next_free = free_head;
        if (free_head) free_head->prev_free = b;
        free_head = b;
    }

    void list_remove(MockTlsfBlock* b) noexcept {
        if (b->prev_free) b->prev_free->next_free = b->next_free;
        else free_head = b->next_free;
        if (b->next_free) b->next_free->prev_free = b->prev_free;
        b->prev_free = b->next_free = nullptr;
        b->size_and_flags &= ~kBlockFreeBit;
    }

    void* add_pool(void* mem, uint64_t bytes) noexcept {
        if (!mem || bytes < 64) return nullptr;
        // Also reserve the mock first block’s unused 8-byte predecessor field inside the mapping.
        const uint64_t usable = (bytes - 24ULL) & ~7ULL;
        auto* first = reinterpret_cast<MockTlsfBlock*>(static_cast<uint8_t*>(mem));
        first->prev_phys_unused = 0;
        first->size_and_flags = usable | kBlockFreeBit;
        // Tail sentinel: size == 0, busy (not free).
        auto* sentinel = next_phys(first);
        sentinel->prev_phys_unused = reinterpret_cast<uintptr_t>(first);
        sentinel->size_and_flags = kBlockPrevFreeBit;
        list_insert(first);
        return mem;
    }

    void* alloc(size_t size, size_t align) noexcept {
        if (size == 0) return nullptr;
        const size_t req = std::max<size_t>((size + 7ULL) & ~7ULL, kBlockMinSize);
        const size_t a = std::max<size_t>(align, 8ULL);
        for (MockTlsfBlock* cur = free_head; cur != nullptr; cur = cur->next_free) {
            uint64_t avail = block_size(cur);
            const uintptr_t raw_ptr = reinterpret_cast<uintptr_t>(block_to_ptr(cur));
            size_t gap = (-raw_ptr) & (a - 1);
            while (gap && gap < kBlockMinSize + 8) gap += a;
            if (avail < req + gap) continue;
            list_remove(cur);
            if (gap) {
                cur->size_and_flags = (cur->size_and_flags & kBlockPrevFreeBit) | (gap - 8);
                list_insert(cur);
                auto* lead = cur;
                cur = next_phys(lead);
                avail -= gap;
                cur->prev_phys_unused = reinterpret_cast<uintptr_t>(lead);
                cur->size_and_flags = avail | kBlockPrevFreeBit;
            }
            // Split if enough remainder for a free block + 8-byte header.
            const uint64_t rem = avail - req;
            if (rem >= kBlockMinSize + 8ULL) {
                cur->size_and_flags = (cur->size_and_flags & kBlockPrevFreeBit) | req;
                auto* tail = next_phys(cur);
                tail->prev_phys_unused = 0;
                tail->size_and_flags = (rem - 8ULL) | kBlockFreeBit;
                auto* after = next_phys(tail);
                after->prev_phys_unused = reinterpret_cast<uintptr_t>(tail);
                after->size_and_flags |= kBlockPrevFreeBit;
                list_insert(tail);
            } else {
                auto* after = next_phys(cur);
                after->size_and_flags &= ~kBlockPrevFreeBit;
            }
            return block_to_ptr(cur);
        }
        return nullptr;
    }

    void free(void* ptr) noexcept {
        if (!ptr) return;
        MockTlsfBlock* b = ptr_to_block(ptr);
        CHECK(!is_free(b));
        // Coalesce with next physical block if free.
        MockTlsfBlock* nxt = next_phys(b);
        if (is_free(nxt)) {
            list_remove(nxt);
            b->size_and_flags = (b->size_and_flags & kBlockPrevFreeBit) | (block_size(b) + block_size(nxt) + 8ULL);
        }
        // Coalesce with previous physical block if free.
        if ((b->size_and_flags & kBlockPrevFreeBit) != 0) {
            auto* prev = reinterpret_cast<MockTlsfBlock*>(b->prev_phys_unused);
            CHECK(prev && is_free(prev));
            list_remove(prev);
            prev->size_and_flags = (prev->size_and_flags & kBlockPrevFreeBit) | (block_size(prev) + block_size(b) + 8ULL);
            b = prev;
        }
        MockTlsfBlock* after = next_phys(b);
        after->prev_phys_unused = reinterpret_cast<uintptr_t>(b);
        after->size_and_flags |= kBlockPrevFreeBit;
        list_insert(b);
    }
};

// Exact 0x110-byte FakeTlsfAllocator matching VOXELSTORE-DYNAMIC.md §1.1 layout!
struct FakeTlsfAllocator {
    void* vtable = nullptr;                // +0x000
    MockTlsfControl* control = nullptr;    // +0x008 (heap+0x00)
    char name_storage[0x60]{};             // +0x010 (heap+0x08)
    uint8_t flags = kFlagAllowNull;        // +0x070
    uint8_t pad71[7]{};                    // +0x071
    void* primary_ptr = nullptr;           // +0x078
    uint64_t primary_size = 0;             // +0x080
    void* grow_alloc = nullptr;            // +0x088
    uint64_t grow_chunk_size = 0;          // +0x090
    void* extra_head = nullptr;            // +0x098
    AllocatorStatsSnapshot stats{};        // +0x0a0..+0x0f7
    uint32_t spinlock = 0;                 // +0x0f8
    uint32_t padfc = 0;                    // +0x0fc
    void* parent_alloc = nullptr;          // +0x100
    uint8_t is_frozen = 0;                 // +0x108
    uint8_t pad109[7]{};                   // +0x109
};
static_assert(sizeof(FakeTlsfAllocator) == 0x110);

inline Offsets make_mock_offsets() noexcept {
    Offsets o{};
    o.world_store = 0x1220;
    o.vstore_alloc = 0x08;
    o.vstore_params_terraforming_size = 0x18;
    o.vstore_chunk_map = 0x120;
    o.hmap_count = 0x54;
    o.vstore_mip_set = 0x5300;
    o.mip_set_count = 0x38;
    o.tlsf_heap = 0x08;
    o.tlsf_parent_alloc = static_cast<int64_t>(offsetof(FakeTlsfAllocator, parent_alloc));
    o.tlsf_spinlock = static_cast<int64_t>(offsetof(FakeTlsfAllocator, spinlock));
    o.tlsf_primary_ptr = static_cast<int64_t>(offsetof(FakeTlsfAllocator, primary_ptr));
    o.tlsf_primary_size = static_cast<int64_t>(offsetof(FakeTlsfAllocator, primary_size));
    o.tlsf_control = static_cast<int64_t>(offsetof(FakeTlsfAllocator, control));
    o.tlsf_stats_used = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, used_bytes));
    o.tlsf_stats_live_count = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, live_alloc_count));
    o.tlsf_is_frozen = static_cast<int64_t>(offsetof(FakeTlsfAllocator, is_frozen));
    o.tlsf_flags = static_cast<int64_t>(offsetof(FakeTlsfAllocator, flags));
    o.heap_name_ptr = 0x08;
    o.heap_name_len = 0x10;
    o.heap_pool_count = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, pool_count)) - o.tlsf_heap;
    o.heap_peak_pools = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, peak_pool_count)) - o.tlsf_heap;
    o.heap_committed = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, committed_pool_bytes)) - o.tlsf_heap;
    o.heap_peak_committed = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, peak_committed_bytes)) - o.tlsf_heap;
    o.heap_capacity = static_cast<int64_t>(offsetof(FakeTlsfAllocator, stats) + offsetof(AllocatorStatsSnapshot, total_capacity_bytes)) - o.tlsf_heap;
    return o;
}

inline void mock_yield() noexcept { std::this_thread::yield(); }

struct MockHostOps {
    std::mutex map_mu;
    std::unordered_map<void*, uint64_t> live_mappings;
    std::atomic<uint64_t> total_allocs{0};
    std::atomic<uint64_t> total_frees{0};
    OsMemBudget budget = compute_os_budget(32ULL << 30, 20ULL << 30, 24ULL << 30);
    bool fail_valloc = false;
    uint64_t largest_mapping = UINT64_MAX;
    bool fail_add_pool = false;
    uint8_t* freeze_after_attach = nullptr;

    void (*on_query)(void*) = nullptr;
    void* on_query_data = nullptr;
    void (*on_release)(void*) = nullptr;
    void* on_release_data = nullptr;
    OsMemBudget query_os_budget() noexcept {
        if (on_query) on_query(on_query_data);
        return budget;
    }

    void* virtual_alloc(uint64_t bytes) noexcept {
        if (fail_valloc || bytes > largest_mapping) return nullptr;
        void* p = ::mmap(nullptr, static_cast<size_t>(bytes), PROT_READ | PROT_WRITE,
                         MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (p == MAP_FAILED) return nullptr;
        {
            std::lock_guard<std::mutex> l(map_mu);
            live_mappings[p] = bytes;
        }
        ++total_allocs;
        return p;
    }

    void virtual_free(void* base) noexcept {
        uint64_t sz = 0;
        {
            std::lock_guard<std::mutex> l(map_mu);
            auto it = live_mappings.find(base);
            CHECK(it != live_mappings.end());
            sz = it->second;
            live_mappings.erase(it);
        }
        CHECK(::munmap(base, static_cast<size_t>(sz)) == 0);
        if (on_release) on_release(on_release_data);
        ++total_frees;
    }

    void* tlsf_add_pool(void* control, void* mem, uint64_t bytes) noexcept {
        if (fail_add_pool) return nullptr;
        void* pool = static_cast<MockTlsfControl*>(control)->add_pool(mem, bytes);
        if (freeze_after_attach) std::atomic_ref<uint8_t>(*freeze_after_attach).store(1);
        return pool;
    }

    bool fail_free = false;
    bool tlsf_free(void* control, void* ptr) noexcept {
        if (fail_free) return false;
        static_cast<MockTlsfControl*>(control)->free(ptr);
        return true;
    }

    void (*yield_thread)() noexcept = &mock_yield;
};

}  // namespace kb_tlsf_mock
