// SPDX-License-Identifier: MIT
// Diagnostics for CoreCLR / Kiln.Host load failures (clr.cpp) without Windows-only dependencies for host testing.
#pragma once

#include <cstdint>
#include <string>
#include <string_view>

namespace kiln::clr {

inline bool is_dbghelp_dll_name(std::string_view name) {
    const size_t slash = name.find_last_of("/\\");
    if (slash != std::string_view::npos) name.remove_prefix(slash + 1);
    if (name.size() != 11) return false;
    constexpr std::string_view kTarget = "dbghelp.dll";
    for (size_t i = 0; i < 11; ++i) {
        unsigned char a = static_cast<unsigned char>(name[i]);
        if (a >= 'A' && a <= 'Z') a = static_cast<unsigned char>(a - 'A' + 'a');
        if (a != static_cast<unsigned char>(kTarget[i])) return false;
    }
    return true;
}

/// A text of a version resource (VS_VERSIONINFO: "CompanyName", "FileDescription", "FileVersion"), printable ASCII only and
/// at most 80 characters: it comes out of somebody's file and goes into a log line. Empty when there is none.
inline std::string version_text(std::string_view resource, std::string_view key) {
    std::string wide;
    for (char c : key) wide += c, wide += '\0';
    wide.append(2, '\0');
    size_t at = 0;
    while ((at = resource.find(wide, at)) != std::string_view::npos && at % 2) ++at;
    if (at == std::string_view::npos) return {};
    std::string out;
    for (size_t i = (at + wide.size() + 3) & ~size_t{3}; i + 1 < resource.size() && out.size() < 80; i += 2) {
        const auto lo = static_cast<unsigned char>(resource[i]), hi = static_cast<unsigned char>(resource[i + 1]);
        if (!lo && !hi) break;
        out += !hi && lo >= 0x20 && lo < 0x7F ? static_cast<char>(lo) : '?';
    }
    while (!out.empty() && out.back() == ' ') out.pop_back();
    return out;
}

/// "dbghelp.dll (Some Tool, Some Company, file version 1.2)"
inline std::string describe_dll(const std::string& name, std::string_view resource) {
    std::string about;
    for (const char* key : {"FileDescription", "CompanyName"})
        if (const std::string text = version_text(resource, key); !text.empty()) about += (about.empty() ? "" : ", ") + text;
    if (const std::string version = version_text(resource, "FileVersion"); !version.empty())
        about += (about.empty() ? "file version " : ", file version ") + version;
    return name + " (" + (about.empty() ? "no name or version in it" : about) + ")";
}

/// kiln.log's error when .NET did not start under Wine and another tool's dbghelp.dll is in the process.
inline std::string clr_foreign_dbghelp_error(const std::string& described, uint32_t hresult) {
    if (described.empty() || hresult != 0x8007013d) return {};
    return "clr: .NET did not start (0x8007013d). Wine or Proton loaded " + described +
           " from the game folder. It may lack a function .NET needs. Please update Kiln and check the clr lines in kiln.log.";
}

}  // namespace kiln::clr
