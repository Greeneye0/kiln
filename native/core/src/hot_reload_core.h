// SPDX-License-Identifier: MIT
// Shared hot-reload primitives for native mods (native/core/src/native_mods.cpp) and hosted Greeneye mods
// (native/plugins/greeneye/src/hot.cpp, ported from Greeneye Loader 1.2.2/1.2.4, MIT, Copyright (c) 2026 Greeneye0).
//
// Portable C++20: uses SRWLOCK / VirtualAlloc on Windows and std::shared_mutex / std::calloc on POSIX host tests so
// every concurrency invariant can be verified under ThreadSanitizer as well as Windows/Wine.
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <string_view>
#include <unordered_map>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace kiln::hot_core {

// Per-mod shared/exclusive gate lock.
// Shared acquisitions happen on every outermost enter() on a thread; exclusive acquisitions use try_lock() ONLY
// (never blocking lock()), so nested shared acquires across one or several mods can never deadlock against a swap.
class GateLock {
public:
    GateLock() = default;
    GateLock(const GateLock&) = delete;
    GateLock& operator=(const GateLock&) = delete;

#ifdef _WIN32
    void lock_shared() noexcept { AcquireSRWLockShared(&lock_); }
    void unlock_shared() noexcept { ReleaseSRWLockShared(&lock_); }
    bool try_lock() noexcept { return TryAcquireSRWLockExclusive(&lock_) != FALSE; }
    void unlock() noexcept { ReleaseSRWLockExclusive(&lock_); }
    SRWLOCK* native_handle() noexcept { return &lock_; }

private:
    SRWLOCK lock_ = SRWLOCK_INIT;
#else
    void lock_shared() { lock_.lock_shared(); }
    void unlock_shared() { lock_.unlock_shared(); }
    bool try_lock() { return lock_.try_lock(); }
    void unlock() { lock_.unlock(); }

private:
    std::shared_mutex lock_;
#endif
};

// Per-thread counted lease stack (kMaxNest = 64, matching Greeneye Loader's hot.cpp).
// Nested enters on the same thread for the same mod do not re-acquire its gate; only the outermost entry acquires
// shared and the outermost leave releases shared. Overflow beyond kMaxNest returns false so the detour calls straight
// through without touching mod state or locks.
template <class ModT, class GenT, unsigned kMaxNest = 64u>
struct ThreadLeases {
    ModT* stack[kMaxNest]{};
    unsigned depth = 0;
    unsigned overflow = 0;
    GenT* staging = nullptr;
    ModT* swapping = nullptr;
    bool in_reload = false;

    bool holds(const ModT* mod) const noexcept {
        for (unsigned i = 0; i < depth; ++i)
            if (stack[i] == mod) return true;
        return false;
    }

    bool any_held() const noexcept { return depth != 0 || overflow != 0; }

    template <class LockSharedFn, class ActiveGenFn>
    bool enter(GenT* gen, ModT* mod, LockSharedFn&& lock_shared, ActiveGenFn&& active_gen,
               bool suppress_lock = false) noexcept {
        if (depth == kMaxNest) {
            ++overflow;
            return false;
        }
        if (suppress_lock || gen == staging || mod == swapping) mod = nullptr;
        if (mod && !holds(mod)) lock_shared(*mod);
        stack[depth++] = mod;
        return mod && active_gen(*mod) == gen;
    }

    template <class UnlockSharedFn>
    void leave(UnlockSharedFn&& unlock_shared) noexcept {
        if (overflow) {
            --overflow;
            return;
        }
        if (!depth) return;
        ModT* mod = stack[--depth];
        if (mod && !holds(mod)) unlock_shared(*mod);
    }
};

// Process-lived zeroed memory surviving hot reloads, keyed by UTF-8 string.
// Leaf lock: never calls out and never acquires another lock while held.
// First call with `size > 0` allocates zeroed memory and fixes the size for the life of the process.
// Subsequent calls with a different non-zero size report `matched = false` and still report the winning `actual_size`
// without reallocating or crashing.
class KeepStore {
public:
    enum class Status { Ok, NotFound, SizeMismatch, InvalidArgument, OutOfMemory };

    KeepStore() = default;
    KeepStore(const KeepStore&) = delete;
    KeepStore& operator=(const KeepStore&) = delete;

    // Strict lookup/allocation for Kiln's native mod keep(key, size, &ptr, &actual_size):
    //  - key == nullptr or empty -> InvalidArgument
    //  - size == 0 -> queries existing block (Ok + ptr/actual_size if present, NotFound if absent)
    //  - first call with size > 0 -> allocates zeroed block, Ok + ptr + size
    //  - later call with same size -> Ok + ptr + size
    //  - later call with different size -> SizeMismatch, *out_ptr = nullptr, *out_size = winning size
    Status get(const char* key, size_t size, void** out_ptr, size_t* out_size) {
        if (out_ptr) *out_ptr = nullptr;
        if (out_size) *out_size = 0;
        if (!key || !*key || !out_ptr) return Status::InvalidArgument;
        std::lock_guard lock(mu_);
        const auto it = blocks_.find(key);
        if (it != blocks_.end()) {
            if (out_size) *out_size = it->second.size;
            if (size != 0 && size != it->second.size) return Status::SizeMismatch;
            *out_ptr = it->second.ptr;
            return Status::Ok;
        }
        if (size == 0) return Status::NotFound;
        void* p = alloc_zeroed(size);
        if (!p) return Status::OutOfMemory;
        blocks_.emplace(std::string(key), Block{p, size});
        *out_ptr = p;
        if (out_size) *out_size = size;
        return Status::Ok;
    }

    // Greeneye Loader ABI compatibility: first size wins and returns the existing pointer directly (size == 0 allocates
    // 1 byte on first call).
    void* get_or_create_compat(const char* key, size_t size) {
        if (!key) return nullptr;
        std::lock_guard lock(mu_);
        const auto it = blocks_.find(key);
        if (it != blocks_.end()) return it->second.ptr;
        const size_t alloc_size = size ? size : 1;
        void* p = alloc_zeroed(alloc_size);
        if (!p) return nullptr;
        blocks_.emplace(std::string(key), Block{p, alloc_size});
        return p;
    }

    // For host tests only (production never frees kept memory).
    void clear_for_test() {
        std::lock_guard lock(mu_);
        for (auto& [k, b] : blocks_) free_block(b.ptr);
        blocks_.clear();
    }

    size_t count() const {
        std::lock_guard lock(mu_);
        return blocks_.size();
    }

private:
    struct Block {
        void* ptr = nullptr;
        size_t size = 0;
    };

    static void* alloc_zeroed(size_t size) noexcept {
#ifdef _WIN32
        return VirtualAlloc(nullptr, size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
#else
        return std::calloc(1, size);
#endif
    }

    static void free_block(void* p) noexcept {
        if (!p) return;
#ifdef _WIN32
        VirtualFree(p, 0, MEM_RELEASE);
#else
        std::free(p);
#endif
    }

    mutable std::mutex mu_;
    std::unordered_map<std::string, Block> blocks_;
};

// Builds the shadow copy filename `<stem>.<pid>.<generation>.dll` shared by kiln-greeneye and native mod hot reload
// (matches crates/kiln-manage/src/foreign_overlap.rs).
inline std::wstring shadow_copy_name(std::wstring_view dll_filename, uint64_t pid, unsigned generation) {
    const size_t slash = dll_filename.find_last_of(L"\\/");
    std::wstring stem(slash == std::wstring_view::npos ? dll_filename : dll_filename.substr(slash + 1));
    if (stem.size() > 4) stem.resize(stem.size() - 4);
    return stem + L"." + std::to_wstring(pid) + L"." + std::to_wstring(generation) + L".dll";
}

}  // namespace kiln::hot_core
