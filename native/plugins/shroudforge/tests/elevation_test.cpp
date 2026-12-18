// SPDX-License-Identifier: MIT
// Host test of src/elevation.h: the __COMPAT_LAYER a ShroudForge helper gets (RunAsInvoker, the game's other layers kept,
// the two that ask for administrator rights dropped), the environment block Kiln passes to CreateProcessW (the variable
// replaced or inserted in Windows' order, every other entry unchanged), and the [sf] line that says ShroudForge's own
// keyboard helper needs administrator rights (error 740). tests/test-elevation.sh builds and runs it.
#include <cstdio>
#include <string>
#include <vector>

#include "elevation.h"

namespace el = ksf::elevation;

static int failures = 0;

static std::string narrow(const std::wstring& w) {
    std::string s;
    for (wchar_t c : w) s += c == L'\0' ? '|' : static_cast<char>(c);
    return s;
}

static void expect(bool ok, const char* what, const std::string& got = {}) {
    if (ok) return;
    std::printf("FAIL %s%s%s\n", what, got.empty() ? "" : ": got ", got.c_str());
    ++failures;
}

static void layers(const wchar_t* current, const wchar_t* want) {
    const std::wstring got = el::invoker_layers(current);
    expect(got == want, (std::string("invoker_layers(\"") + narrow(current) + "\") == \"" + narrow(want) + "\"").c_str(),
           narrow(got));
}

// A block as GetEnvironmentStringsW gives it, from entries ("" ends it)
static std::vector<wchar_t> block_of(std::initializer_list<const wchar_t*> entries) {
    std::vector<wchar_t> b;
    for (const wchar_t* e : entries) {
        for (const wchar_t* p = e; *p; ++p) b.push_back(*p);
        b.push_back(L'\0');
    }
    b.push_back(L'\0');
    if (entries.size() == 0) b.push_back(L'\0');
    return b;
}

static void block(const std::vector<wchar_t>& in, const std::vector<wchar_t>& want, const char* what) {
    const auto got = el::environment_with(in.data(), el::kCompatLayer, L"RunAsInvoker");
    expect(got == want, what, narrow(std::wstring(got.begin(), got.end())));
}

int main() {
    // the helper's layers: RunAsInvoker first, the game's own display/compat layers kept, elevation requests dropped
    layers(L"", L"RunAsInvoker");
    layers(L"HighDpiAware", L"RunAsInvoker HighDpiAware");
    layers(L"RunAsAdmin", L"RunAsInvoker");
    layers(L"runasadmin HIGHDPIAWARE", L"RunAsInvoker HIGHDPIAWARE");
    layers(L"RunAsHighest  Win8RTM\tDisableThemes ", L"RunAsInvoker Win8RTM DisableThemes");
    layers(L"RunAsInvoker", L"RunAsInvoker");
    layers(L"HighDpiAware RunAsInvoker runasinvoker", L"RunAsInvoker HighDpiAware");
    layers(L"RunAsAdministrator", L"RunAsInvoker RunAsAdministrator");  // only the exact words go

    // the block: inserted where Windows keeps it sorted (names compared upper-cased, so '_' comes after every letter,
    // "windir" too, and before '~'), the hidden "=C:" entries first
    block(block_of({L"=C:=C:\\game", L"ALLUSERSPROFILE=C:\\ProgramData", L"Path=C:\\Windows", L"windir=C:\\Windows",
                    L"~tilde=1"}),
          block_of({L"=C:=C:\\game", L"ALLUSERSPROFILE=C:\\ProgramData", L"Path=C:\\Windows", L"windir=C:\\Windows",
                    L"__COMPAT_LAYER=RunAsInvoker", L"~tilde=1"}),
          "inserted after windir, before ~");
    block(block_of({L"Path=x", L"windir=y", L"__compat_layer=RunAsAdmin", L"~z=1"}),
          block_of({L"Path=x", L"windir=y", L"__COMPAT_LAYER=RunAsInvoker", L"~z=1"}), "an existing entry (any case) replaced");
    block(block_of({L"__COMPAT_LAYER=RunAsAdmin", L"__COMPAT_LAYER=Again"}), block_of({L"__COMPAT_LAYER=RunAsInvoker"}),
          "every entry of that name dropped");
    block(block_of({L"~z=1"}), block_of({L"__COMPAT_LAYER=RunAsInvoker", L"~z=1"}), "first");
    block(block_of({L"A=1", L"B=2"}), block_of({L"A=1", L"B=2", L"__COMPAT_LAYER=RunAsInvoker"}), "last");
    block(block_of({}), block_of({L"__COMPAT_LAYER=RunAsInvoker"}), "an empty block");
    {
        const auto got = el::environment_with(nullptr, el::kCompatLayer, L"RunAsInvoker");
        expect(got == block_of({L"__COMPAT_LAYER=RunAsInvoker"}), "no block at all");
    }
    // values with '=' and an entry whose name only starts like ours stay untouched
    block(block_of({L"X=a=b", L"__COMPAT_LAYERS=keep"}),
          block_of({L"X=a=b", L"__COMPAT_LAYER=RunAsInvoker", L"__COMPAT_LAYERS=keep"}), "a longer name is another one");

    // the game's value read from its block
    {
        const auto b = block_of({L"=C:=C:\\x", L"windir=y", L"__Compat_Layer=HighDpiAware RunAsAdmin"});
        expect(el::environment_value(b.data(), el::kCompatLayer) == L"HighDpiAware RunAsAdmin", "value found without case");
        const auto none = block_of({L"=C:=C:\\x", L"windir=y"});
        expect(el::environment_value(none.data(), el::kCompatLayer).empty(), "no value");
        expect(el::environment_value(nullptr, el::kCompatLayer).empty(), "no block");
        // the block Kiln passes: the game's own layers, RunAsInvoker first
        const auto passed = el::environment_with(b.data(), el::kCompatLayer,
                                                 el::invoker_layers(el::environment_value(b.data(), el::kCompatLayer)));
        expect(passed == block_of({L"=C:=C:\\x", L"windir=y", L"__COMPAT_LAYER=RunAsInvoker HighDpiAware"}),
               "the helper's block from the game's", narrow(std::wstring(passed.begin(), passed.end())));
    }

    // ShroudForge's own lines (MrIngramm's kiln.log, 0.2.0-dev.33.16)
    expect(el::sf_helper_needs_elevation("[E 2026-12-18 18:43:37,209 UTC] [hotkeys] SDL input stopped error=Could not start "
                                         "isolated SDL input: The requested operation requires elevation. (os error 740)"),
           "the [hotkeys] line");
    expect(el::sf_helper_needs_elevation("[W 2026-12-18 18:43:37,210 UTC] [runtime] Keyboard shortcuts unavailable: Could "
                                         "not start isolated SDL input: The requested operation requires elevation. (os "
                                         "error 740)"),
           "the [runtime] line");
    expect(!el::sf_helper_needs_elevation("[E ...] [hotkeys] SDL input stopped error=Could not start isolated SDL input: "
                                          "The system cannot find the file specified. (os error 2)"),
           "another error is not 740");
    expect(!el::sf_helper_needs_elevation("[I ...] [mod] my mod says (os error 740)"), "a mod's own text");

    const std::string a = el::advice("Modloader window", "F:\\Steam\\steamapps\\common\\Enshrouded\\shroudforge\\shroudforge.exe");
    expect(a.rfind("Modloader window could not start (error 740): Windows is set to run F:\\Steam\\", 0) == 0, "advice start", a);
    expect(a.find("untick \"Run this program as an administrator\"") != std::string::npos &&
               a.find("\"Change settings for all users\"") != std::string::npos,
           "advice names both boxes", a);
    const std::string again = el::advice_again("World Editor window");
    expect(again.rfind("World Editor window could not start either (error 740): ", 0) == 0 &&
               again.find("Run this program as an administrator") != std::string::npos &&
               again.find("shroudforge.exe") == std::string::npos,
           "a later helper gets a short line, not the advice again", again);

    if (failures) {
        std::printf("%d failure(s)\n", failures);
        return 1;
    }
    std::printf("elevation: all checks passed\n");
    return 0;
}
