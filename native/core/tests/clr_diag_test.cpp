// SPDX-License-Identifier: MIT
#include "../src/clr_diag.h"

#include <cassert>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>

int main() {
    using namespace kiln::clr;
    unsigned checks = 0;

    // dbghelp.dll filename check
    assert(is_dbghelp_dll_name("dbghelp.dll") && is_dbghelp_dll_name("DBGHELP.DLL") &&
           is_dbghelp_dll_name("Z:\\games\\Enshrouded\\dbghelp.dll") &&
           !is_dbghelp_dll_name("dxgi.dll") && !is_dbghelp_dll_name("dbghelp_orig.dll"));
    checks += 5;

    // OptiScaler PE marker detection (ASCII + UTF-16LE, case insensitive)
    assert(is_optiscaler_pe_bytes("...OptiScaler.ini..."));
    assert(is_optiscaler_pe_bytes("...OPTISCALER.LOG..."));
    const std::string wide = {'o', 0, 'p', 0, 't', 0, 'i', 0, 's', 0, 'c', 0, 'a', 0, 'l', 0, 'e', 0, 'r', 0, '.', 0, 'i', 0, 'n', 0, 'i', 0};
    assert(is_optiscaler_pe_bytes(wide));
    assert(!is_optiscaler_pe_bytes("SymInitialize"));
    checks += 4;

    const auto tmp = std::filesystem::temp_directory_path() / "kiln-clr-diag-test";
    std::filesystem::remove_all(tmp);
    std::filesystem::create_directories(tmp);
    {
        std::ofstream(tmp / "dbghelp.dll", std::ios::binary) << "MZ...OptiScaler.ini";
        std::ofstream(tmp / "other.dll", std::ios::binary) << "MZ...SymInitialize";
    }
    assert(is_optiscaler_pe_file(tmp / "dbghelp.dll"));
    assert(!is_optiscaler_pe_file(tmp / "other.dll"));
    assert(!is_optiscaler_pe_file(tmp / "missing.dll"));
    std::filesystem::remove_all(tmp);
    checks += 3;

    // Warning text only under Wine/Proton when dbghelp.dll is OptiScaler
    assert(clr_optiscaler_dbghelp_warning(false, true, 0x8007013d).empty());
    assert(clr_optiscaler_dbghelp_warning(true, false, 0x8007013d).empty());
    const std::string w = clr_optiscaler_dbghelp_warning(true, true, 0x8007013d);
    assert(w.find("dbghelp.dll") != std::string::npos);
    assert(w.find("Wine/Proton") != std::string::npos);
    assert(w.find("0x8007013d") != std::string::npos);
    assert(w.find("dxgi.dll") != std::string::npos);
    assert(w.find("dxgi=n,b") != std::string::npos);
    checks += 7;

    // What a DLL says about itself, out of a version resource; hostile and missing ones too
    auto wide16 = [](std::string_view t) { std::string o; for (char c : t) o += c, o += '\0'; return o; };
    auto entry = [&](std::string& r, std::string_view key, std::string_view value) {
        r.resize((r.size() + 3) & ~size_t{3});
        r += std::string(6, '\1') + wide16(key) + std::string(2, '\0');
        r.resize((r.size() + 3) & ~size_t{3});
        r += wide16(value) + std::string(2, '\0');
    };
    std::string res;
    entry(res, "CompanyName", "Some Company");
    entry(res, "FileDescription", "Some Tool");
    entry(res, "FileVersion", "1.2.3");
    assert(version_text(res, "CompanyName") == "Some Company" && version_text(res, "FileVersion") == "1.2.3");
    assert(describe_dll("dbghelp.dll", res) == "dbghelp.dll (Some Tool, Some Company, file version 1.2.3)");
    assert(describe_dll("dbghelp.dll", {}) == "dbghelp.dll (no name or version in it)");
    std::string bad;
    entry(bad, "CompanyName", "a\nb\x01" + std::string(500, 'x'));
    assert(version_text(bad, "CompanyName").size() == 80 && version_text(bad, "CompanyName").starts_with("a?b?x"));
    assert(version_text(res.substr(0, 6 + 24), "CompanyName").empty());
    for (size_t n = 0; n <= res.size(); ++n) (void)describe_dll("x", std::string_view(res).substr(0, n));
    const std::string why = clr_foreign_dbghelp_error("dbghelp.dll (Some Tool)", 0x8007013d);
    assert(why.starts_with("clr: ") && why.find("(0x8007013d)") != std::string::npos && why.find("dbghelp.dll (Some Tool)") != std::string::npos);
    checks += 7;

    std::printf("clr_diag: %u checks passed\n", checks);
    return 0;
}
