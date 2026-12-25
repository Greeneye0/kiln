// SPDX-License-Identifier: MIT
// EMF's v13 settings cases as conformance checks of kiln-emf (kiln#215).
//
// The cases and their names are EMF's (matenm and the EMF contributors, MIT; EMF 0.6.24 tests/test_api_settings.cpp).
// There they run through EMF's core state over a fake ini backend. Here the production settings.cpp is linked and the
// calls go through the slots fill_settings() wires; emf.hpp (which kiln-emf ships) is used as it is. What stands in for
// EMF's fake ini: the files themselves. The store reads and writes <configDir>/emf/<mod>.ini, mirrors it to
// <game>/emf/config/<mod>.ini and writes a schema snapshot under <configDir>/.schema/emf, so a case reads the ini
// back from disk and the snapshot (label, help, live, the choices) from the schema, both under a temporary folder
// (P.config and P.emf point there; the fixture removes it). The disk thread's io_post() runs its job at once here.
//
// A case tagged [differs] asserts what kiln-emf does where that is not what EMF does; the tag's text names the row in
// docs/kiln/emf-parity.md. [differs?] is a difference the parity table does not say is deliberate (the case asserts
// what kiln-emf does today). `conformance_test_api_settings --test-case="*[differs*" --list-test-cases` lists both.
//
// The store has no reset and keeps its watchers for good: every case declares its settings under a mod id of its own
// (the fixture's mod and other), and a watcher takes the case it belongs to as its user value and does nothing for
// another case. The changes that wait are delivered when a case ends. Where only the log wording differs, the case
// asserts Kiln's wording (EMF's text is in the comment).
//
// Re-seated (10 of EMF's 13).
// Left out (3):
//  - "api v13: the table has the settings and mod info functions; has_v13 checks the size": only the table's layout
//    (tests/abi_test.cpp has it); every case here fails if fill_settings() leaves a slot empty.
//  - "api v13: mod_info and mod_info_at read the registry": mod_info and mod_info_at are in api_core.cpp, which is
//    Win32 (the PE headers of the game exe, module handles) and does not link on Linux without a large stub of it. The
//    mod_info half of "api sizes: setting_declare and mod_info take the v13 size ..." and the mod_info line of
//    "emf.hpp v13: setting helpers and change callbacks with lambdas" are left out for the same reason.
//  - "api v13: a faulting change callback's log names the module that holds it, not only the changed mod": the fault
//    line is written by guarded() (seh.cpp, Win32 structured exceptions), which is a stub here; the callback switched
//    off after a fault is "api v13: a faulting change callback is switched off and logged".
#include <doctest.h>

#include <unistd.h>

#include <cstdarg>
#include <cstring>
#include <fstream>
#include <functional>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

#if defined(__SANITIZE_ADDRESS__)
#include <sanitizer/lsan_interface.h>
#endif

#include "emf/emf.hpp"
#include "emf_internal.h"
#include "nlohmann/json.hpp"

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_SERVER;
Services S;
Paths P;
thread_local Context t_ctx;
std::vector<std::unique_ptr<Mod>> g_mods;
std::mutex g_mods_mutex;
static Mod mod;
static std::vector<std::string> g_lines;
static bool g_fault = false;  // a callback that "faults" sets it; guarded() then answers false, as a caught fault does
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
Mod* find_mod(std::string_view) { return nullptr; }
const char* mod_name(const Mod*) { return "mod"; }
bool valid_mod_id(std::string_view id) {  // mods.cpp's rule
    if (id.empty() || id.size() > 48 || id.back() == '.') return false;
    for (char c : id)
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-')) return false;
    return true;
}
void unsupported(const Mod*, const char* fn, const char* why) { g_lines.push_back(std::string(fn) + " unsupported: " + (why ? why : "")); }
void refuse(const Mod*, const char* fn, const char* why, bool) { g_lines.push_back(std::string(fn) + " refused: " + why); }
void note_call(const char*) {}
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(vformat(fmt, ap));
    va_end(ap);
}
void mod_logf(const Mod*, int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(vformat(fmt, ap));
    va_end(ap);
}
uint64_t now_ms() { return 1000; }
uint64_t qpc_ns() { return 0; }
bool guarded(Mod*, const char* what, ThunkFn fn, void* ctx) {
    g_fault = false;
    fn(ctx);
    const bool ok = !g_fault;
    g_fault = false;
    if (!ok) g_lines.push_back(std::string(what) + " faulted");
    return ok;
}
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
std::string path_utf8(const std::filesystem::path& p) { return p.string(); }
bool write_file_atomic(const std::filesystem::path& p, std::string_view data) {
    std::error_code ec;
    std::filesystem::create_directories(p.parent_path(), ec);
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f.write(data.data(), static_cast<std::streamsize>(data.size()));
    return static_cast<bool>(f);
}
void io_post(const char*, std::function<void()> job) { job(); }
}  // namespace kemf
using namespace kemf;

namespace {

int g_case = 0;
int g_gen = 0;  // the case a watcher belongs to

struct Seen {
    EmfWorld* world;
    std::string mod, key;
};
std::vector<Seen> g_seen;
int g_faults = 0;

EmfWorld* const kWorld = reinterpret_cast<EmfWorld*>(0x7000);

void on_change(EmfWorld* w, const char* mod_id, const char* key, void* user) {
    if (reinterpret_cast<intptr_t>(user) != g_gen) return;
    g_seen.push_back({w, mod_id, key});
}
void crashing_change(EmfWorld*, const char*, const char*, void* user) {
    if (reinterpret_cast<intptr_t>(user) != g_gen) return;
    ++g_faults;
    g_fault = true;
}
void fake_log(const char* mod_id, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_lines.push_back(std::string("[") + mod_id + "] " + vformat(fmt, ap));
    va_end(ap);
}

// setting_declare takes this many bytes of a definition (through `choices`: EMF's kSettingDefV13Size)
constexpr uint32_t kSettingDefV13Size = offsetof(EmfSettingDef, choices) + sizeof(const char*);

EmfSettingDef int_def(const char* key, const char* dflt, double mn, double mx) {
    EmfSettingDef d{};
    d.size = sizeof(EmfSettingDef);
    d.key = key;
    d.type = EMF_SETTING_INT;
    d.label = "Radius";
    d.help = "How far";
    d.default_value = dflt;
    d.min = mn;
    d.max = mx;
    d.flags = EMF_SETTING_HAS_MIN | EMF_SETTING_HAS_MAX | EMF_SETTING_LIVE;
    return d;
}

bool any_log(const std::string& needle) {
    for (const auto& l : g_lines)
        if (l.find(needle) != std::string::npos) return true;
    return false;
}

struct Fixture {
    std::filesystem::path root;
    EmfApi table{};
    std::string mymod, other;  // this case's mod ids
    Fixture() {
        g_lines.clear(), g_seen.clear();
        g_faults = 0;
        g_fault = false;
        ++g_case;
        g_gen = g_case;
        mymod = "mymod" + std::to_string(g_case);
        other = "other" + std::to_string(g_case);
        root = std::filesystem::temp_directory_path() /
               ("kiln-emf-conformance-settings-" + std::to_string(getpid()) + "-" + std::to_string(g_case));
        std::filesystem::remove_all(root);
        P.config = root / "config";
        P.emf = root / "game" / "emf";
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        table.log = &fake_log;
        fill_settings(&table);
        REQUIRE(table.setting_declare);
        REQUIRE(table.setting_int);
        REQUIRE(table.setting_float);
        REQUIRE(table.setting_text);
        REQUIRE(table.setting_set);
        REQUIRE(table.on_setting_changed);
    }
    ~Fixture() {
        settings_after_step(kWorld, EMF_WORLD_SERVER);  // what waits is delivered, to watchers that ignore it
        emf::api_ref() = nullptr;
        std::error_code ec;
        std::filesystem::remove_all(root, ec);
    }
    void pump() { settings_after_step(kWorld, EMF_WORLD_SERVER); }
    void* me() const { return reinterpret_cast<void*>(static_cast<intptr_t>(g_case)); }
    std::string read_ini(const std::string& id) const {
        std::ifstream f(P.config / "emf" / (id + ".ini"));
        std::stringstream s;
        s << f.rdbuf();
        return s.str();
    }
    // the value of `key` in the mod's own ini (the section [<mod>])
    std::string ini_value(const std::string& id, const std::string& key) const {
        std::istringstream in(read_ini(id));
        std::string line;
        while (std::getline(in, line))
            if (line.compare(0, key.size() + 1, key + "=") == 0) return line.substr(key.size() + 1);
        return "<none>";
    }
    nlohmann::json schema(const std::string& id) {
        Mod m;
        m.id = id;
        m.name = id;
        settings_write_schema(&m);
        std::ifstream f(P.config / ".schema" / "emf" / (id + ".json"));
        return nlohmann::json::parse(f);
    }
};

}  // namespace

TEST_CASE("api v13: declare, read and change settings") {
    Fixture f;
    const EmfApi* a = &f.table;
    const char* my = f.mymod.c_str();
    EmfSettingDef d = int_def("radius", "10", 2, 50);
    REQUIRE(a->setting_declare(my, &d));
    CHECK(a->setting_int(my, "radius", -1) == 10);
    CHECK(a->setting_float(my, "radius", -1.0) == 10.0);
    CHECK(a->setting_int(my, "nope", -1) == -1);
    CHECK(a->setting_int(f.other.c_str(), "radius", -1) == -1);
    const auto doc = f.schema(f.mymod);
    REQUIRE(doc["entries"].size() == 2);  // the mod's switch, then radius
    const auto& e = doc["entries"][1];
    CHECK(e["label"] == "Radius");
    CHECK(e["help"] == "How far");
    CHECK(e["requiresRestart"] == false);  // live
    CHECK(e["min"] == 2);
    CHECK(e["max"] == 50);

    CHECK(a->setting_set(my, "radius", "25"));
    CHECK(a->setting_int(my, "radius", -1) == 25);
    CHECK(f.ini_value(f.mymod, "radius") == "25");
    CHECK_FALSE(a->setting_set(my, "radius", "99"));  // out of range: refused and logged
    CHECK(any_log("radius"));
    CHECK_FALSE(a->setting_set(my, "nope", "1"));

    EmfSettingDef c{};
    c.size = sizeof c;
    c.key = "place";
    c.type = EMF_SETTING_CHOICE;
    c.choices = "top right|bottom right|bottom left";
    c.default_value = "bottom right";
    REQUIRE(a->setting_declare(my, &c));
    CHECK(a->setting_int(my, "place", -1) == 1);
    CHECK(f.schema(f.mymod)["entries"][2]["choices"].size() == 3);

    EmfSettingDef t{};
    t.size = sizeof t;
    t.key = "greeting";
    t.type = EMF_SETTING_TEXT;
    t.default_value = "hello there";
    REQUIRE(a->setting_declare(my, &t));
    char buf[6];
    CHECK(a->setting_text(my, "greeting", buf, sizeof buf) == 11);  // the full length
    CHECK(std::string(buf) == "hello");                             // cut and NUL-terminated
    CHECK(a->setting_text(my, "nope", buf, sizeof buf) == 0);
    CHECK(buf[0] == '\0');

    EmfSettingDef bad = int_def("enabled", "1", 0, 1);
    CHECK_FALSE(a->setting_declare(my, &bad));  // reserved key
    EmfSettingDef short_def = int_def("x", "1", 0, 9);
    short_def.size = 8;
    CHECK_FALSE(a->setting_declare(my, &short_def));  // size field too small
    CHECK_FALSE(a->setting_declare("Bad Id", &d));
}

TEST_CASE("api v13: a hand-edited ini value that a setting_declare had to change is logged") {
    Fixture f;
    {
        const auto file = P.config / "emf" / (f.mymod + ".ini");
        std::filesystem::create_directories(file.parent_path());
        std::ofstream(file) << "[" << f.mymod << "]\nradius=999\n";  // above the maximum of 50
    }
    EmfSettingDef d = int_def("radius", "10", 1, 50);
    REQUIRE(f.table.setting_declare(f.mymod.c_str(), &d));
    CHECK(f.table.setting_int(f.mymod.c_str(), "radius", 0) == 50);
    CHECK(any_log("999 was fitted to 50"));  // EMF: "999 in the ini became 50"
    CHECK(f.ini_value(f.mymod, "radius") == "50");
}

TEST_CASE("api v13: change callbacks run once per change after a world step; others' mods are not told") {
    Fixture f;
    const EmfApi* a = &f.table;
    EmfSettingDef d = int_def("radius", "10", 2, 50);
    a->setting_declare(f.mymod.c_str(), &d);
    a->setting_declare(f.other.c_str(), &d);
    g_seen.clear();
    a->on_setting_changed(f.mymod.c_str(), on_change, f.me());
    a->on_setting_changed(nullptr, on_change, f.me());  // every mod
    a->setting_set(f.mymod.c_str(), "radius", "20");
    a->setting_set(f.other.c_str(), "radius", "30");
    CHECK(g_seen.empty());  // nothing until a world steps
    f.pump();
    REQUIRE(g_seen.size() == 3);  // mymod: both watchers; other: only the every-mod watcher
    CHECK(g_seen[0].world == kWorld);
    CHECK(g_seen[0].mod == f.mymod);
    CHECK(g_seen[0].key == "radius");
    CHECK(g_seen[2].mod == f.other);
    f.pump();
    CHECK(g_seen.size() == 3);  // each change once
}

TEST_CASE("api v13: a faulting change callback is switched off and logged") {
    Fixture f;
    const EmfApi* a = &f.table;
    EmfSettingDef d = int_def("radius", "10", 2, 50);
    a->setting_declare(f.mymod.c_str(), &d);
    g_faults = 0;
    a->on_setting_changed(f.mymod.c_str(), crashing_change, f.me());
    a->setting_set(f.mymod.c_str(), "radius", "20");
    f.pump();
    CHECK(g_faults == 1);
    CHECK(any_log("on_setting_changed"));
    a->setting_set(f.mymod.c_str(), "radius", "21");
    f.pump();
    CHECK(g_faults == 1);  // not called again
}

TEST_CASE("api sizes: setting_declare and mod_info take the v13 size (not sizeof); mod_info writes nothing past it") {
    Fixture f;
    const EmfApi* a = &f.table;
    EmfSettingDef d = int_def("radius", "10", 2, 50);
    d.size = kSettingDefV13Size;
    CHECK(a->setting_declare(f.mymod.c_str(), &d));
    EmfSettingDef d2 = int_def("other", "1", 0, 9);
    d2.size = kSettingDefV13Size - 1;
    CHECK_FALSE(a->setting_declare(f.mymod.c_str(), &d2));
}

TEST_CASE("emf.hpp v13: setting helpers and change callbacks with lambdas") {
    std::vector<std::string> keys;
    Fixture f;
    REQUIRE(emf::init(&f.table));
    const char* my = f.mymod.c_str();
    EmfSettingDef d = int_def("radius", "10", 2, 50);
    f.table.setting_declare(my, &d);
    CHECK(emf::setting_int(my, "radius", 0) == 10);
    CHECK(emf::setting_float(my, "radius", 0.0) == 10.0);
    CHECK(emf::setting_text(my, "radius") == "10");
    CHECK_FALSE(emf::setting_bool(my, "nope", false));
    CHECK(emf::set_setting(my, "radius", "12"));
    f.pump();  // delivered before the watcher below exists
#if defined(__SANITIZE_ADDRESS__)
    __lsan_disable();  // emf.hpp keeps the functor's holder for as long as the mod lives
#endif
    emf::on_setting_changed(my, [&keys](emf::World w, const std::string& key) {
        CHECK(w.raw() == kWorld);
        keys.push_back(key);
    });
#if defined(__SANITIZE_ADDRESS__)
    __lsan_enable();
#endif
    emf::set_setting(my, "radius", "13");
    f.pump();
    CHECK(keys == std::vector<std::string>{"radius"});
}

TEST_CASE("api v13: setting_text tells an empty value from an undeclared setting (buf[1] is 0 only for a value)") {
    Fixture f;
    const char* my = f.mymod.c_str();
    EmfSettingDef k{};
    k.size = sizeof k;
    k.key = "key";
    k.type = EMF_SETTING_KEY;
    k.default_value = "";
    REQUIRE(f.table.setting_declare(my, &k));
    char buf[4];
    std::memset(buf, 1, sizeof buf);
    CHECK(f.table.setting_text(my, "key", buf, sizeof buf) == 0);
    CHECK(buf[0] == '\0');
    CHECK(buf[1] == '\0');  // declared, empty
    std::memset(buf, 1, sizeof buf);
    CHECK(f.table.setting_text(my, "nope", buf, sizeof buf) == 0);
    CHECK(buf[0] == '\0');
    CHECK(buf[1] == 1);  // not declared: left alone
}

TEST_CASE("emf.hpp: setting_text gives an empty value as \"\"; the fallback only when the setting is not declared") {
    Fixture f;
    REQUIRE(emf::init(&f.table));
    const char* my = f.mymod.c_str();
    EmfSettingDef k{};
    k.size = sizeof k;
    k.key = "key";
    k.type = EMF_SETTING_KEY;
    k.default_value = "J";
    REQUIRE(f.table.setting_declare(my, &k));
    CHECK(emf::setting_text(my, "key", "X") == "J");
    REQUIRE(emf::set_setting(my, "key", ""));          // the player cleared it: no key
    CHECK(emf::setting_text(my, "key", "X").empty());  // not the fallback
    CHECK(emf::setting_text(my, "nope", "X") == "X");  // not declared
}

TEST_CASE("emf.hpp: a C++ exception in an on_setting_changed functor is caught, logged for the mod, and it stays on") {
    int calls = 0;
    Fixture f;
    REQUIRE(emf::init(&f.table));
    const char* my = f.mymod.c_str();
    EmfSettingDef d = int_def("radius", "10", 2, 50);
    f.table.setting_declare(my, &d);
    f.pump();
#if defined(__SANITIZE_ADDRESS__)
    __lsan_disable();  // emf.hpp keeps the functor's holder for as long as the mod lives
#endif
    emf::on_setting_changed(my, [&calls](emf::World, const std::string&) {
        ++calls;
        throw std::runtime_error("bad value");
    });
#if defined(__SANITIZE_ADDRESS__)
    __lsan_enable();
#endif
    emf::set_setting(my, "radius", "13");
    f.pump();
    CHECK(calls == 1);
    bool logged = false;
    for (const auto& l : g_lines) logged |= l.find(f.mymod) != std::string::npos && l.find("bad value") != std::string::npos;
    CHECK_MESSAGE(logged, "the log names the mod and the exception");
    emf::set_setting(my, "radius", "14");
    f.pump();
    CHECK(calls == 2);  // not switched off: an exception is not a fault
}

TEST_CASE("emf.hpp: setting_rgba reads a color setting as 0xRRGGBBAA; the fallback when undeclared or not a colour") {
    Fixture f;
    REQUIRE(emf::init(&f.table));
    const char* my = f.mymod.c_str();
    Mod m;  // as the core declares a mod.json "color" setting
    m.id = f.mymod;
    m.name = f.mymod;
    m.settings_json = R"([{"key": "tint", "type": "color", "default": "#FFD070"}])";
    settings_load_mod(&m);
    CHECK(emf::setting_rgba(my, "tint", 0) == 0xFFD070FFu);
    REQUIRE(emf::set_setting(my, "tint", "#08f"));
    CHECK(emf::setting_rgba(my, "tint", 0) == 0x0088FFFFu);
    CHECK(emf::setting_rgba(my, "nope", 0x12345678u) == 0x12345678u);
    EmfSettingDef t{};
    t.size = sizeof t;
    t.key = "word";
    t.type = EMF_SETTING_TEXT;
    t.default_value = "green";
    REQUIRE(f.table.setting_declare(my, &t));
    CHECK(emf::setting_rgba(my, "word", 7u) == 7u);
}
