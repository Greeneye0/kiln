// SPDX-License-Identifier: MIT
#pragma once
#include <cstdint>
#include <string_view>
namespace ksf {
// The ShroudForge releases whose runtime this adapter drives (version.json "version"): shroudforge-runtime.dll with the
// four bootstrap exports and kfc-runtime.dll with native ABI 12, both loaded by full path from one folder.
inline bool supported_version(std::string_view version) {
    return version == "1.7.8" || version == "1.7.9" || version == "1.8.0" || version == "1.8.1" || version == "1.8.2" ||
           version == "1.8.3" || version == "1.8.4" || version == "1.8.5";
}
inline bool supported_abi(uint32_t abi) { return abi == 12; }

// From 1.8.5 ShroudForge links its runtime and its native runtime into one DLL in the game folder, its dbghelp.dll
// (upstream 517c9b2a, 96a666ee), which exports the native runtime's KfcRuntime* functions but none of the shroudforge_*
// bootstrap functions; loading that DLL starts ShroudForge's own loader. Kiln's bundled build of the fork keeps the two
// DLLs (the fork's kiln/build.sh), so 1.8.5 is supported bundled, but an installed ShroudForge of 1.8.5 or newer has no
// runtime Kiln can drive: a shroudforge-runtime.dll in its shroudforge/ folder is left from an older release (its
// Updater moves such files aside only when its own update records prove it installed them). True for a version.json
// version of 1.8.5 or newer (a suffix such as -dev.1 counts with its number); false for an older one and for one that
// does not start with MAJOR.MINOR.PATCH.
inline bool runtime_in_dbghelp(std::string_view version) {
    uint32_t part[3] = {};
    size_t i = 0;
    for (int n = 0; n < 3; ++n) {
        if (n && (i >= version.size() || version[i++] != '.')) return false;
        const size_t start = i;
        while (i < version.size() && version[i] >= '0' && version[i] <= '9' && i - start < 9)
            part[n] = part[n] * 10 + static_cast<uint32_t>(version[i++] - '0');
        if (i == start) return false;
    }
    if (i < version.size() && version[i] >= '0' && version[i] <= '9') return false;  // a part of ten digits or more
    return part[0] > 1 || (part[0] == 1 && (part[1] > 8 || (part[1] == 8 && part[2] >= 5)));
}

// An installed ShroudForge whose shroudforge-runtime.dll this adapter drives ("Use my installed ShroudForge").
inline bool installed_runtime_supported(std::string_view version) {
    return supported_version(version) && !runtime_in_dbghelp(version);
}
} // namespace ksf
