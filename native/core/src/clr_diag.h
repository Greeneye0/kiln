// SPDX-License-Identifier: MIT
// Diagnostics for CoreCLR / Kiln.Host load failures (clr.cpp) without Windows-only dependencies for host testing.
#pragma once

#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>
#include <string_view>

namespace kiln::clr {

inline bool contains_ascii_or_utf16_ci(std::string_view hay, std::string_view needle) {
    if (needle.empty()) return true;
    auto eq = [](unsigned char a, unsigned char b) {
        if (a >= 'A' && a <= 'Z') a = static_cast<unsigned char>(a - 'A' + 'a');
        if (b >= 'A' && b <= 'Z') b = static_cast<unsigned char>(b - 'A' + 'a');
        return a == b;
    };
    if (hay.size() >= needle.size()) {
        for (size_t i = 0; i + needle.size() <= hay.size(); ++i) {
            bool ok = true;
            for (size_t j = 0; j < needle.size(); ++j) {
                if (!eq(static_cast<unsigned char>(hay[i + j]), static_cast<unsigned char>(needle[j]))) {
                    ok = false;
                    break;
                }
            }
            if (ok) return true;
        }
    }
    const size_t wide_len = needle.size() * 2;
    if (hay.size() >= wide_len) {
        for (size_t i = 0; i + wide_len <= hay.size(); ++i) {
            bool ok = true;
            for (size_t j = 0; j < needle.size(); ++j) {
                if (!eq(static_cast<unsigned char>(hay[i + j * 2]), static_cast<unsigned char>(needle[j])) ||
                    hay[i + j * 2 + 1] != '\0') {
                    ok = false;
                    break;
                }
            }
            if (ok) return true;
        }
    }
    return false;
}

inline bool is_optiscaler_pe_bytes(std::string_view bytes) {
    return contains_ascii_or_utf16_ci(bytes, "optiscaler.ini") || contains_ascii_or_utf16_ci(bytes, "optiscaler.log");
}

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

inline bool is_optiscaler_pe_file(const std::filesystem::path& file) {
    std::error_code ec;
    const auto sz = std::filesystem::file_size(file, ec);
    if (ec || sz == 0 || sz > 64ull * 1024 * 1024) return false;
    std::ifstream in(file, std::ios::binary);
    if (!in) return false;
    std::string buf(static_cast<size_t>(sz), '\0');
    in.read(buf.data(), static_cast<std::streamsize>(sz));
    const auto got = static_cast<size_t>(in.gcount());
    return is_optiscaler_pe_bytes(std::string_view(buf.data(), got));
}

inline std::string clr_optiscaler_dbghelp_warning(bool under_wine, bool dbghelp_is_optiscaler, uint32_t hresult) {
    if (!under_wine || !dbghelp_is_optiscaler) return {};
    char code[24]{};
    if (hresult != 0) std::snprintf(code, sizeof code, " (0x%08x)", static_cast<unsigned>(hresult));
    return std::string("clr: OptiScaler is loaded as dbghelp.dll under Wine/Proton, which breaks .NET host startup") +
           code + "; rename dbghelp.dll to dxgi.dll in the game folder and change WINEDLLOVERRIDES from dbghelp=n,b to dxgi=n,b";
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
    char code[24]{};
    if (hresult != 0) std::snprintf(code, sizeof code, " (0x%08x)", static_cast<unsigned>(hresult));
    return std::string("clr: .NET did not start") + code + ", and the game folder has another tool's " + described +
           " in place of the system's, which is the likely reason. Move that file out of the game folder and start again, or update Kiln";
}

}  // namespace kiln::clr
