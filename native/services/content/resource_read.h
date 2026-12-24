// SPDX-License-Identifier: MIT
#pragma once

#include <cstddef>
#include <cstdint>

namespace kc {
bool rd(uintptr_t address, void* out, size_t n);

namespace gd {

// Kiln's config adds (gamedata_packs.cpp add_config) and every other list Kiln moved (note_moved_list): true when
// [address, address + count) lies inside one block Kiln made in its near memory for a list header inside the resource
// [begin, begin + size): an added config, or the array that replaced the header's. Such a block is never freed. Takes its
// own lock (a leaf): any thread, with or without the store's.
bool config_add_bytes(uintptr_t begin, size_t size, uintptr_t address, size_t count);

// A list Kiln moves out of a resource into its near memory (a header inside the resource re-pointed at a block near_alloc made:
// the registry's item config add, a time edit's sorted events, a pack's or the registry's rows, link and id lists, recipe and drop
// stacks, the barber's lists, an item's visual models, the crafting menu's lists): note the block [at, at + n) with that header,
// right after near_alloc and before the header is written, so config_add_bytes counts it for the resource holding the header,
// and a view reads the moved list as the game does. A block an element of a moved list points at is noted with the same header:
// where Kiln's copies nest (the crafting menu's tabs, subcategories and recipe ids), a header inside the resource the chain
// starts from (the menu collection's), as a block's own header may lie in another copy. gamedata_packs.cpp installs the notes
// (the ones its config adds make); unset in a build without it (host tests): nothing is noted.
inline void (*moved_list_note)(uintptr_t at, size_t n, uintptr_t header) = nullptr;
inline void note_moved_list(uintptr_t at, size_t n, uintptr_t header) {
    if (const auto note = moved_list_note) note(at, n, header);
}

// Restrict the resource-data reads of a reflected walk. Reflection metadata has a separate
// lifetime and uses ordinary guarded reads. Suspend this scope before calling out of the walk.
// `also`: bytes of Kiln's own the walk may read besides the resource, where Kiln's writes point
// out of it (config_add_bytes: the configs a pack's config add made for an ability's event, and the
// lists Kiln moved). It is asked with this scope's resource, so it answers for that resource only.
class ResourceReadScope {
public:
    struct Span {
        uintptr_t begin;
        size_t size;
    };
    using Also = bool (*)(uintptr_t begin, size_t size, uintptr_t address, size_t count);
    ResourceReadScope(const void* data, size_t size, Also also = nullptr)
        : begin_(reinterpret_cast<uintptr_t>(data)), size_(size), also_(also), previous_(active_) {
        active_ = data ? this : nullptr;
    }
    explicit ResourceReadScope(Span s, Also also = nullptr)
        : begin_(s.begin), size_(s.size), also_(also), previous_(active_) {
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
        return active_->also_ && active_->also_(active_->begin_, active_->size_, address, count);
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
