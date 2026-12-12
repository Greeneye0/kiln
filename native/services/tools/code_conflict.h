// SPDX-License-Identifier: MIT
#pragma once
#include "../../core/src/hooks_protect_internal.h"
#include "services/kiln_hooks.h"
#include <string>
#include <string_view>

namespace kt {
// sigdb's destination text can name a relay before the module. Keep the file and optional location,
// never the relay address, module offset or the raw file/live bytes from the diagnostic.
inline std::string module_of(std::string_view by) {
    if (by.starts_with("jmp to ")) by.remove_prefix(7);
    else if (by.starts_with("call redirected to ")) by.remove_prefix(19);
    else return {};
    if (by.starts_with("a relay at 0x")) {
        const auto at = by.find(" for ");
        if (at == by.npos) return {};
        by.remove_prefix(at + 5);
    }
    // The delimiter is +0x followed by a hex offset. A file name can itself contain "+0x".
    for (auto offset = by.find("+0x"); offset != by.npos; offset = by.find("+0x", offset + 3)) {
        const auto tail = by.find_first_not_of("0123456789abcdefABCDEF", offset + 3);
        if (tail == offset + 3 || (tail != by.npos && !by.substr(tail).starts_with(" ["))) continue;
        std::string name(by.substr(0, offset));
        if (name.find_first_of("/\\:") != name.npos) return {};
        // module_place.h uses forward slashes under the game directory and the full path elsewhere.
        // Keep game-relative locations for duplicate DLL names. Never copy a private absolute path into a row.
        if (tail != by.npos && by.ends_with(']')) {
            const auto path = by.substr(tail + 2, by.size() - tail - 3);
            if (!path.empty() && !path.starts_with('/') && path.find_first_of("\\:") == path.npos)
                name += by.substr(tail);
        }
        return name;
    }
    return by.starts_with("0x") ? "code outside any module" : "";
}

// Filled only after the original bytes match and code_state explicitly refuses a foreign change.
// Diagnostics never participate in deciding whether to install the hook.
struct CodeConflict {
    const char* symbol = nullptr;
    uintptr_t address = 0;
    size_t size = 0;

    bool known(const KilnHooksApi* hooks, const char* name, uintptr_t at, size_t extent) {
        uint32_t state = KILN_CODE_UNKNOWN;
        uint64_t generation = 0;
        if (hooks->code_state(at, extent, &state, &generation) != KILN_OK) return false;
        if (state == KILN_CODE_FOREIGN) *this = {name, at, extent};
        return state == KILN_CODE_ORIGINAL || state == KILN_CODE_MANAGED;
    }

    std::string describe(const KilnApi* api) const {
        // Attribute only the first foreign change in the checked range. The hook map also lists managed
        // detours and earlier observations of the symbol, neither of which identifies this refusal.
        const auto* info = api && api->service ? static_cast<const KilnHooksInternalApi*>(api->service(
            {KILN_HOOKS_INTERNAL_SERVICE, sizeof(KILN_HOOKS_INTERNAL_SERVICE) - 1}, KILN_HOOKS_INTERNAL_VERSION)) : nullptr;
        std::string module;
        char note[384]{};
        if (info && info->header.size >= offsetof(KilnHooksInternalApi, describe_code_conflict) + sizeof(info->describe_code_conflict) &&
            info->describe_code_conflict && info->describe_code_conflict(address, size, note, sizeof note) == KILN_OK) {
            std::string_view detail(note);
            const auto at = detail.find("], ");
            if (at != detail.npos) {
                detail.remove_prefix(at + 3);
                if (detail.ends_with(')')) detail.remove_suffix(1);
                module = module_of(detail);
            }
        }
        if (module.empty()) module = "another module";
        return std::string("symbol ") + symbol + ": changed by " + module +
               " (hooked or patched by someone else); Kiln does not put its own hook over it";
    }
};
} // namespace kt
