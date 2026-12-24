// SPDX-License-Identifier: MIT
// Pure Vulkan hook checks, also exercised by tests/vk_hooks_test.cpp on the host.
#pragma once
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kui::vk_hooks {

// safetyhook decodes up to 14 bytes plus one x86 instruction (at most 15 bytes).
inline constexpr size_t probe_size = 32;
using Bytes = std::array<uint8_t, probe_size>;

struct Snapshot {
    uintptr_t address = 0;
    size_t size = 0;  // the actual overwritten instruction span, not an arbitrary 16 bytes
    Bytes original{}, patch{};
    bool have_patch = false;
};

enum class Canary { First, Moved, Ours, Pristine, Reloaded, Foreign, Unreadable };

struct Mapping {
    uintptr_t address, owner;
    uint64_t loads, unloads;
};

inline bool replaced(const Mapping& old, const Mapping& now) {
    return old.owner && (now.loads != old.loads ||
        (now.unloads != old.unloads && now.owner != old.owner && now.address != old.address));
}

inline Canary classify(const Snapshot& old, uintptr_t now, const Bytes* bytes, bool owner_replaced) {
    if (!now || !bytes) return Canary::Unreadable;
    if (!old.address) return Canary::First;
    // A different export address alone does not prove the previous hook is dead (forwarders/aliases).
    if (now != old.address) return owner_replaced ? Canary::Moved : Canary::Foreign;
    if (old.have_patch && old.size && std::memcmp(bytes->data(), old.patch.data(), old.size) == 0) return Canary::Ours;
    if (old.size && std::memcmp(bytes->data(), old.original.data(), old.size) == 0) return Canary::Pristine;
    // A confirmed replacement of the code owner proves a new mapping, even when its prologue changed or an overlay
    // got there first. An unload notice alone, or one for some other vulkan-1.dll, is not that proof.
    return owner_replaced ? Canary::Reloaded : Canary::Foreign;
}

inline bool may_hook(Canary c) {
    return c == Canary::First || c == Canary::Moved || c == Canary::Pristine || c == Canary::Reloaded;
}

// Recognise our actual safetyhook jump even if somebody changed the NOPs/trailing bytes. Windows' pristine loader
// thunks also start with jumps: only a destination in OUR trampoline (or directly at OUR detour) counts.
inline bool own_jump(const Bytes& b, uintptr_t at, uintptr_t trampoline, size_t size, uintptr_t detour) {
    if (b[0] == 0xe9) {
        int32_t displacement;
        std::memcpy(&displacement, b.data() + 1, sizeof displacement);
        const uintptr_t to = at + 5 + static_cast<uintptr_t>(displacement);
        if (to >= trampoline && to - trampoline < size) return true;
    }
    if (b[0] == 0xff && b[1] == 0x25) {
        uint32_t displacement;
        uintptr_t to;
        std::memcpy(&displacement, b.data() + 2, sizeof displacement);
        std::memcpy(&to, b.data() + 6, sizeof to);
        if (!displacement && to == detour) return true;
    }
    return false;
}

inline bool contains(uintptr_t base, size_t size, uintptr_t address) {
    return address >= base && address - base < size;
}

// Under Wine (vk_resolvers.h): a resolver gave `resolved` for a name exported at `exported`. True when a detour on the
// export misses the calls through it: another function, in winevulkan.dll itself. Another address in another module is a
// tool that wraps the resolver (OptiScaler), not such a Wine.
inline bool resolver_bypasses_export(uintptr_t exported, uintptr_t resolved, uintptr_t resolved_owner, uintptr_t winevulkan) {
    return exported && resolved && resolved != exported && winevulkan && resolved_owner == winevulkan;
}

// Under Wine: what vulkan-1.dll is, so which hooks go in (vk.cpp). Only `forwarder` does without the hooks on
// vkGetInstanceProcAddr and vkGetDeviceProcAddr.
enum class WineVulkan {
    forwarder,  // Wine's own: every export forwards to winevulkan.dll, whose resolvers hand out those same functions
    crossover,  // Wine's own, but its resolvers hand out other functions of winevulkan than the exports
    loader,     // the exports aren't winevulkan's: a real Vulkan loader, whose resolvers give the driver's and layers' own
};

// `exported` and `resolved`: vkCreateInstance by GetProcAddress and by vkGetInstanceProcAddr; the owners: the modules
// the two lie in (0 none); `winevulkan`: that module (0 not loaded: the GetProcAddress above loads it when it forwards).
inline WineVulkan wine_vulkan(uintptr_t exported, uintptr_t resolved, uintptr_t resolved_owner, uintptr_t exported_owner,
                              uintptr_t winevulkan) {
    if (resolver_bypasses_export(exported, resolved, resolved_owner, winevulkan)) return WineVulkan::crossover;
    if (exported && (!winevulkan || exported_owner != winevulkan)) return WineVulkan::loader;
    return WineVulkan::forwarder;
}

}  // namespace kui::vk_hooks
