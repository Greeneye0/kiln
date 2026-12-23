// SPDX-License-Identifier: MIT
// Under Wine: whether vkGetInstanceProcAddr hands out the functions vulkan-1.dll exports, which is where Kiln's hooks are
// (vk.cpp). In a header so that tests/load_hook/harness.cpp asks a real Wine with the same lines.
#pragma once
#include <windows.h>

#include "vk_hooks.h"

namespace kui::vk_hooks {

struct HandedOut {
    void* exported = nullptr;  // vkCreateInstance by GetProcAddress
    void* resolved = nullptr;  // vkCreateInstance by vkGetInstanceProcAddr
    bool bypass = false;       // the hooks on the exports miss calls through resolved functions (resolver_bypasses_export)
};

// `vulkan` is vulkan-1.dll, `code` the name of the module its functions are in (winevulkan.dll). A name, not a handle:
// vulkan-1.dll forwards every export to winevulkan.dll and imports nothing from it, so winevulkan.dll may be loaded only
// by the first lookup below, and a handle taken before the call would be null (GitHub PR 413, CrossOver).
// For a time when no hook of Kiln's is on vkGetInstanceProcAddr: its answers are Kiln's own functions afterwards.
// vkCreateInstance is a name the function answers without an instance, from a table: no Vulkan library or driver is
// loaded for it (Wine 9.0 to 11.0's source).
inline HandedOut look_up(HMODULE vulkan, const wchar_t* code) {
    using Resolver = void*(WINAPI*)(void*, const char*);
    HandedOut h;
    const auto resolver = reinterpret_cast<Resolver>(reinterpret_cast<void*>(GetProcAddress(vulkan, "vkGetInstanceProcAddr")));
    h.exported = reinterpret_cast<void*>(GetProcAddress(vulkan, "vkCreateInstance"));
    if (!resolver || !h.exported) return h;
    h.resolved = resolver(nullptr, "vkCreateInstance");
    HMODULE owner = nullptr;
    if (h.resolved)
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           reinterpret_cast<LPCWSTR>(h.resolved), &owner);
    h.bypass = resolver_bypasses_export(reinterpret_cast<uintptr_t>(h.exported), reinterpret_cast<uintptr_t>(h.resolved),
                                        reinterpret_cast<uintptr_t>(owner), reinterpret_cast<uintptr_t>(GetModuleHandleW(code)));
    return h;
}

}  // namespace kui::vk_hooks
