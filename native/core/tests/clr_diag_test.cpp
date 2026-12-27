// SPDX-License-Identifier: MIT
#include "../src/clr_diag.h"

#include <cassert>
#include <cstdio>
#include <string>

int main() {
    using namespace kiln::clr;
    unsigned checks = 0;

    // dbghelp.dll filename check
    assert(is_dbghelp_dll_name("dbghelp.dll") && is_dbghelp_dll_name("DBGHELP.DLL") &&
           is_dbghelp_dll_name("Z:\\games\\Enshrouded\\dbghelp.dll") &&
           !is_dbghelp_dll_name("dxgi.dll") && !is_dbghelp_dll_name("dbghelp_orig.dll"));
    checks += 5;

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
    assert(why.find("Move") == std::string::npos && why.find("update Kiln") != std::string::npos);
    assert(clr_foreign_dbghelp_error("dbghelp.dll", 0x8007007e).empty());
    assert(clr_foreign_dbghelp_error("", 0x8007013d).empty());
    checks += 10;

    std::printf("clr_diag: %u checks passed\n", checks);
    return 0;
}
