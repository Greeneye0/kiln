// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf client mod input routing, no game addresses or game writes)
// Only the loaded EMF package's own normal USER32 import is a mod shortcut.
// The game, Kiln's input service, other plugins and the OS keep their own input.
#include "emf_internal.h"
#include "mod_keys.h"
#include "../../compat/mod_import.h"
#include <psapi.h>

namespace kemf {
namespace {
std::atomic<const KilnUiApi*> keyboard_ui{nullptr};

SHORT WINAPI mod_poll(int vk) {
    return mod_key_state(keyboard_ui.load(std::memory_order_acquire), vk, &GetAsyncKeyState);
}

bool pin(LPCWSTR address) {
    HMODULE module = nullptr;
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                              address, &module) != FALSE;
}
} // namespace

void unbind_mod_keys() {
    keyboard_ui.store(nullptr, std::memory_order_release);
}

void bind_mod_keys(Mod* m) {
    const auto* ui = S.ui;
    if (!ui || ui->header.size < offsetof(KilnUiApi, mod_keys_blocked) + sizeof(ui->mod_keys_blocked) ||
        !ui->mod_keys_blocked || !m->module) return;
    MODULEINFO info{};
    if (!K32GetModuleInformation(GetCurrentProcess(), m->module, &info, sizeof info)) return;
    try {
        kcompat::mod_import(static_cast<uint8_t*>(info.lpBaseOfDll), info.SizeOfImage, "GetAsyncKeyState",
            reinterpret_cast<uintptr_t>(&mod_poll), &seh_copy, [&](void* slot, uintptr_t value) {
                // Leave a package's own adapter intact. Both callers may outlive on_unload.
                auto* direct = reinterpret_cast<void*>(&GetAsyncKeyState);
                void* current = nullptr;
                if (!seh_copy(&current, slot, sizeof current) || current != direct) return false;
                MEMORY_BASIC_INFORMATION page{};
                if (!VirtualQuery(slot, &page, sizeof page) || page.AllocationBase != m->module ||
                    page.State != MEM_COMMIT || (page.Protect != PAGE_READONLY && page.Protect != PAGE_READWRITE &&
                                                 page.Protect != PAGE_WRITECOPY) ||
                    !pin(reinterpret_cast<LPCWSTR>(&mod_poll)) || !pin(reinterpret_cast<LPCWSTR>(ui->mod_keys_blocked))) {
                    mod_logf(m, KILN_LOG_WARN, "Cannot bind EMF keyboard focus for this package.");
                    return false;
                }
                DWORD old = 0;
                if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old)) {
                    mod_logf(m, KILN_LOG_WARN, "Cannot enable EMF keyboard focus for this package.");
                    return false;
                }
                keyboard_ui.store(ui, std::memory_order_release);
                auto* prev = InterlockedCompareExchangePointer(static_cast<void* volatile*>(slot),
                                                               reinterpret_cast<void*>(value), direct);
                DWORD ignored = 0;
                if (!VirtualProtect(slot, sizeof(void*), old, &ignored))
                    mod_logf(m, KILN_LOG_WARN, "Could not restore the keyboard import page's protection.");
                return prev == direct;
            });
    } catch (...) {
        mod_logf(m, KILN_LOG_WARN, "Cannot read this package's keyboard imports.");
    }
}
} // namespace kemf
