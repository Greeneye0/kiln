// SPDX-License-Identifier: MIT
#pragma once

#include <cstddef>
#include <cstdint>

namespace kc {
bool rd(uintptr_t address, void* out, size_t n);

namespace gd {

// Restrict the resource-data reads of a reflected walk. Reflection metadata has a separate
// lifetime and uses ordinary guarded reads. Suspend this scope before calling out of the walk.
// `also`: bytes of Kiln's own the walk may read besides the resource, where Kiln's writes point
// out of it (gd_variant_slots: the configs a pack's config add made for an ability's event).
class ResourceReadScope {
public:
    struct Span {
        uintptr_t begin;
        size_t size;
    };
    using Also = bool (*)(uintptr_t address, size_t count);
    ResourceReadScope(const void* data, size_t size, Also also = nullptr)
        : begin_(reinterpret_cast<uintptr_t>(data)), size_(size), also_(also), previous_(active_) {
        active_ = data ? this : nullptr;
    }
    explicit ResourceReadScope(Span s)
        : begin_(s.begin), size_(s.size), previous_(active_) {
        active_ = s.begin ? this : nullptr;
    }
    ~ResourceReadScope() { active_ = previous_; }
    ResourceReadScope(const ResourceReadScope&) = delete;
    ResourceReadScope& operator=(const ResourceReadScope&) = delete;

    static bool bounded() { return active_ != nullptr; }

    static bool contains(uintptr_t address, size_t count) {
        if (!active_) return true;
        if (address >= active_->begin_) {
            const size_t offset = address - active_->begin_;
            if (offset <= active_->size_ && count <= active_->size_ - offset) return true;
        }
        return active_->also_ && active_->also_(address, count);
    }

private:
    uintptr_t begin_;
    size_t size_;
    Also also_ = nullptr;
    const ResourceReadScope* previous_;
    static inline thread_local const ResourceReadScope* active_ = nullptr;
};

inline bool read_resource_bytes(uintptr_t address, void* out, size_t count) {
    return ResourceReadScope::contains(address, count) && rd(address, out, count);
}

}  // namespace gd
}  // namespace kc
