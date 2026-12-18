// SPDX-License-Identifier: MIT
// kiln-shroudforge: ShroudForge's helpers start with the game's own rights (0.2.0-dev.33.17, MrIngramm on 33.16:
// "Modloader window could not be started (error 740)" at every start, and "Could not start isolated SDL input: The
// requested operation requires elevation. (os error 740)" from ShroudForge's runtime).
//
// CreateProcess answers ERROR_ELEVATION_REQUIRED (740) when Windows is set to run <game>/shroudforge/shroudforge.exe as
// administrator (the "Run this program as an administrator" box of the file's Properties > Compatibility: a RUNASADMIN
// word in its value under HKCU or HKLM ...\AppCompatFlags\Layers) or the exe asks for it in its manifest, while the
// game runs without. The compatibility layer RunAsInvoker in the child's environment (__COMPAT_LAYER) makes Windows
// start it with the rights of the process that starts it instead, as cmd's `set __COMPAT_LAYER=RunAsInvoker` does
// (proved on Windows 11 26300 for both the HKCU and HKLM layer and a requireAdministrator manifest:
// dev33/out/b3317-sf-elevation/REPORT.md). The helpers need no administrator rights: the game has none either.
//
// No Windows code here: tests/test-elevation.sh builds the host test on Linux.
#pragma once
#include <cstddef>
#include <string>
#include <string_view>
#include <vector>

namespace ksf::elevation {

constexpr unsigned long kElevationRequired = 740;  // ERROR_ELEVATION_REQUIRED
constexpr std::wstring_view kCompatLayer = L"__COMPAT_LAYER";
constexpr std::wstring_view kRunAsInvoker = L"RunAsInvoker";

inline wchar_t upper(wchar_t c) { return c >= L'a' && c <= L'z' ? static_cast<wchar_t>(c - L'a' + L'A') : c; }

// Names compared as Windows compares environment names (without case; ASCII is enough for these).
inline int compare_names(std::wstring_view a, std::wstring_view b) {
    for (size_t i = 0; i < a.size() && i < b.size(); ++i) {
        const wchar_t x = upper(a[i]), y = upper(b[i]);
        if (x != y) return x < y ? -1 : 1;
    }
    return a.size() == b.size() ? 0 : a.size() < b.size() ? -1 : 1;
}

// The __COMPAT_LAYER a helper gets: the layers of `current` (the game's own value, which its children inherit anyway)
// without the two that ask Windows for administrator rights (RunAsAdmin, RunAsHighest), and RunAsInvoker first, once.
inline std::wstring invoker_layers(std::wstring_view current) {
    std::wstring out(kRunAsInvoker);
    size_t i = 0;
    while (i < current.size()) {
        while (i < current.size() && (current[i] == L' ' || current[i] == L'\t')) ++i;
        size_t j = i;
        while (j < current.size() && current[j] != L' ' && current[j] != L'\t') ++j;
        const std::wstring_view word = current.substr(i, j - i);
        if (!word.empty() && compare_names(word, L"RunAsAdmin") && compare_names(word, L"RunAsHighest") &&
            compare_names(word, kRunAsInvoker)) {
            out += L' ';
            out += word;
        }
        i = j;
    }
    return out;
}

// The name of one "NAME=value" entry of an environment block ("=C:" for the hidden "=C:=C:\..." entries).
inline std::wstring_view entry_name(std::wstring_view entry) {
    const size_t eq = entry.find(L'=', 1);
    return entry.substr(0, eq == std::wstring_view::npos ? entry.size() : eq);
}

// An environment block for CreateProcessW (CREATE_UNICODE_ENVIRONMENT): `block` as GetEnvironmentStringsW gives it
// ("NAME=value" strings, each ended by a NUL, the last by a second NUL; null or empty: none) with `name` set to `value`.
// An entry of that name (any case) is dropped and the new one goes where Windows keeps the block sorted (names compared
// without case). Every other entry stays as it is, in its order.
inline std::vector<wchar_t> environment_with(const wchar_t* block, std::wstring_view name, std::wstring_view value) {
    std::vector<std::wstring_view> entries;
    if (block) {
        for (const wchar_t* p = block; *p;) {
            const std::wstring_view entry(p);
            p += entry.size() + 1;
            if (compare_names(entry_name(entry), name) != 0) entries.push_back(entry);
        }
    }
    const std::wstring mine = std::wstring(name) + L"=" + std::wstring(value);
    size_t at = 0;
    while (at < entries.size() && compare_names(entry_name(entries[at]), name) < 0) ++at;
    entries.insert(entries.begin() + static_cast<std::ptrdiff_t>(at), std::wstring_view(mine));
    std::vector<wchar_t> out;
    for (const auto& e : entries) {
        out.insert(out.end(), e.begin(), e.end());
        out.push_back(L'\0');
    }
    out.push_back(L'\0');
    return out;
}

// The value of `name` in an environment block (empty when it has none).
inline std::wstring environment_value(const wchar_t* block, std::wstring_view name) {
    if (!block) return {};
    for (const wchar_t* p = block; *p;) {
        const std::wstring_view entry(p);
        p += entry.size() + 1;
        if (compare_names(entry_name(entry), name) == 0) {
            const size_t eq = entry.find(L'=', 1);
            return eq == std::wstring_view::npos ? std::wstring() : std::wstring(entry.substr(eq + 1));
        }
    }
    return {};
}

// One of ShroudForge's own lines (mirrored into kiln.log as "[sf] ...") saying its runtime could not start its keyboard
// helper because Windows asked for administrator rights: "[hotkeys] SDL input stopped error=Could not start isolated
// SDL input: The requested operation requires elevation. (os error 740)", and its runtime's "Keyboard shortcuts
// unavailable: Could not start isolated SDL input: ... (os error 740)".
inline bool sf_helper_needs_elevation(std::string_view line) {
    return line.find("isolated SDL input") != std::string_view::npos &&
           line.find("(os error 740)") != std::string_view::npos;
}

// kiln.log's line when a ShroudForge helper (`what`: "Modloader window", "ShroudForge's keyboard helper") could not
// start because Windows asks for administrator rights for `exe` (error 740): what it means and what to untick. Said
// once per process (processes.cpp); a later helper with the same error gets advice_again.
inline std::string advice(std::string_view what, std::string_view exe) {
    std::string s(what);
    s += " could not start (error 740): Windows is set to run ";
    s += exe;
    s += " as administrator, and the game runs without administrator rights. To fix it, right-click that "
         "shroudforge.exe, open Properties > Compatibility, untick \"Run this program as an administrator\", then click "
         "\"Change settings for all users\" and untick it there too if it is ticked (Kiln's support report lists these "
         "settings)";
    return s;
}

// The line for every later helper that failed the same way in this process: the advice above is not repeated.
inline std::string advice_again(std::string_view what) {
    std::string s(what);
    s += " could not start either (error 740): the same \"Run this program as an administrator\" setting, see the line "
         "above on what to untick";
    return s;
}

}  // namespace ksf::elevation
