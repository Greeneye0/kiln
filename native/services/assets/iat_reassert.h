// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (pure KERNEL32 import-slot pointer comparison for kiln-assets IAT hook reassertion; no game memory or game function)
// kiln.assets: checking the game exe's import slots Kiln hooked, just before the game makes its async IO queue
// (0.2.0-dev.33.13). Pure: no Windows call, so the host tests build it as is (tests/test_iat_reassert.cpp,
// tests/test_container_handle.cpp).
//
// Kiln serves mods' cooked blobs (models, materials, VFX) through five KERNEL32 import slots of the game exe (hooks.cpp
// install_content_hooks): CreateFileW, CreateIoCompletionPort, ReadFile, CloseHandle and GetProcAddress. Ultimate ASI
// Loader, loaded before Kiln, hooks some of the same slots and later writes back what it saved when it hooked them:
// Windows' own function. The slot then skips Kiln's hook: the game opens Kiln's container behind Kiln's back, it never
// joins the completion port Kiln answers on, and every blob Kiln serves reads as an empty file (mods' models invisible).
//
// Each slot holds one of three things (check_slot):
//  - Ours: Kiln's hook. Nothing to do.
//  - PutBack: exactly the export Kiln looked up in kernel32 itself. Someone put Windows' own function back over Kiln's
//    hook. Kiln's hook calls on through that export from now on (never through whatever was in the slot before Kiln's
//    hook: that DLL's hook may be gone or may call the slot again), then Kiln's hook goes back into the slot.
//  - Foreign: anything else, a null slot included: another DLL's hook. Never overwritten: it may call on to Kiln's hook
//    (a DLL that hooked after Kiln), and Kiln's hook calling on to it in turn would loop forever.
#ifndef KILN_ASSETS_IAT_REASSERT_H
#define KILN_ASSETS_IAT_REASSERT_H
#include <cstdint>

namespace ka {

enum class SlotState : uint8_t { Ours, PutBack, Foreign };

inline const char* slot_state_name(SlotState s) noexcept {
    return s == SlotState::Ours ? "ours" : s == SlotState::PutBack ? "put back" : "foreign";
}

// What an import slot holds now (`value`), against Kiln's hook and the export Kiln looked up in kernel32 itself.
inline SlotState check_slot(const void* value, const void* hook, const void* system_export) noexcept {
    if (!value) return SlotState::Foreign;
    if (hook && value == hook) return SlotState::Ours;
    if (system_export && value == system_export) return SlotState::PutBack;
    return SlotState::Foreign;
}

// One slot checked and, when it was put back, hooked again.
struct SlotResult {
    SlotState state = SlotState::Foreign;
    bool written = false;  // PutBack only: Kiln's hook is in the slot again (false: the write was refused)
};

// The decision of check_slot carried out on one slot. `next`: the function pointer Kiln's hook calls on through.
// `write(void*)`: puts a value into the slot, true when it did. A PutBack slot gets `next = system_export` BEFORE
// Kiln's hook is written back, so the hook never runs with a stale `next`; Ours and Foreign touch nothing.
template <class Fn, class Write>
SlotResult reassert_slot(const void* value, Fn hook, Fn system_export, Fn* next, Write&& write) {
    SlotResult r;
    r.state = check_slot(value, reinterpret_cast<const void*>(hook), reinterpret_cast<const void*>(system_export));
    if (r.state != SlotState::PutBack) return r;
    *next = system_export;
    r.written = write(reinterpret_cast<void*>(hook));
    return r;
}

// What reassert_content_imports found, for on_io_create_override's line about the queue.
struct ImportCheck {
    uint32_t put_back = 0;   // slots that held Windows' own function (each hooked again where the write was allowed)
    uint32_t foreign = 0;    // slots that held another DLL's function (left as they are)
    uint32_t failed = 0;     // put-back slots Kiln could not write
    bool get_proc_address_put_back = false;  // the I/O ring lookup's import: the "did not join" line says so
};

}  // namespace ka
#endif
