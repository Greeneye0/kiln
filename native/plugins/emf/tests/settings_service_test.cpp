// SPDX-License-Identifier: MIT
// kiln.emf.settings v1 (src/settings_service.h): the production settings.cpp through the table kiln-emf registers, over
// temporary ini files. Every code of set and get, the lock rule by the mod's side and the hosted world, the generation, and a
// set / get / generation smoke over several threads (run under ASan and UBSan, and under TSan where run.sh builds that).
#include <doctest.h>

#include <unistd.h>

#include <atomic>
#include <cstdarg>
#include <cstring>
#include <fstream>
#include <functional>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#include "emf_internal.h"
#include "nlohmann/json.hpp"
#include "settings_service.h"

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
Paths P;
thread_local Context t_ctx;
std::vector<std::unique_ptr<Mod>> g_mods;
std::mutex g_mods_mutex;
static Mod mod;
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
Mod* find_mod(std::string_view) { return nullptr; }
const char* mod_name(const Mod*) { return "mod"; }
bool valid_mod_id(std::string_view id) { return !id.empty() && id.size() <= 48; }
void unsupported(const Mod*, const char*, const char*) {}
void refuse(const Mod*, const char*, const char*, bool) {}
void note_call(const char*) {}
void logf(int, const char*, ...) {}
void mod_logf(const Mod*, int, const char*, ...) {}
uint64_t now_ms() { return 1000; }
uint64_t qpc_ns() { return 0; }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) {
    fn(ctx);
    return true;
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
std::atomic<uintptr_t> g_server_world{0};  // what the fake session() reports for the server world
std::atomic<bool> g_session_ok{true};
std::atomic<uint32_t> g_state{KILN_SESSION_NONE};
std::vector<std::pair<std::string, std::string>> g_seen;  // on_setting_changed (mod, key), main thread only

KilnResult KILN_CALL fake_session(KilnSessionInfo* out) {
    if (!g_session_ok) return KILN_ERR_UNAVAILABLE;
    std::memset(out->worlds, 0, sizeof out->worlds);
    out->worlds[KILN_WORLD_SERVER] = g_server_world;
    out->state = g_state;
    return KILN_OK;
}
KilnApi g_fake_api{};

void on_change(EmfWorld*, const char* mod_id, const char* key, void* user) {
    if (reinterpret_cast<intptr_t>(user) == g_case) g_seen.push_back({mod_id, key});
}

const char* kSettings = R"([
  {"key":"flag","type":"bool","default":false},
  {"key":"count","type":"int","min":1,"max":10,"default":5},
  {"key":"free_int","type":"int","default":0},
  {"key":"ratio","type":"float","min":0,"max":1,"default":0.5},
  {"key":"vol","type":"slider","min":0,"max":100,"step":5,"default":50},
  {"key":"pick","type":"choice","choices":["low","mid","high"],"default":1},
  {"key":"kind","type":"select","options":[{"value":"a","label":"Alpha"},{"value":"b","label":"Beta"}],"default":"a"},
  {"key":"tint","type":"color","default":"#112233"},
  {"key":"hotkey","type":"keybind","default":"F5"},
  {"key":"note","type":"text","maxLength":8,"default":""},
  {"key":"Mixed","type":"text","default":"x"}
])";

struct Fixture {
    std::filesystem::path root;
    EmfApi table{};
    const KilnEmfSettingsApi* svc = settings_service();
    Fixture() {
        ++g_case;
        g_seen.clear();
        g_server_world = 0;
        g_state = KILN_SESSION_NONE;
        g_session_ok = true;
        g_side = KILN_SIDE_CLIENT;
        g_fake_api.size = sizeof g_fake_api;
        g_fake_api.session = &fake_session;
        g_api = &g_fake_api;
        root = std::filesystem::temp_directory_path() / ("kiln-emf-setsvc-" + std::to_string(getpid()) + "-" + std::to_string(g_case));
        std::filesystem::remove_all(root);
        P.config = root / "config";
        P.emf = root / "game" / "emf";
        table.size = sizeof table;
        table.version = EMF_API_VERSION;
        fill_settings(&table);
        table.on_setting_changed(nullptr, &on_change, reinterpret_cast<void*>(static_cast<intptr_t>(g_case)));
    }
    ~Fixture() {
        settings_after_step(nullptr, EMF_WORLD_SERVER);
        settings_service_sync(false);
        g_mods.clear();
        g_api = nullptr;
        std::error_code ec;
        std::filesystem::remove_all(root, ec);
    }
    // a loaded mod of `side` with the settings above; its id is unique to the case
    std::string load(const char* side, const char* tag = "m", uint32_t status = EMF_MOD_LOADED) {
        auto m = std::make_unique<Mod>();
        m->id = std::string(tag) + std::to_string(g_case) + (side[0] ? side : "none");
        m->name = m->id;
        m->side = side;
        m->settings_json = kSettings;
        settings_load_mod(m.get());
        std::string id = m->id;
        m->status = status;
        g_mods.push_back(std::move(m));
        settings_service_sync(true);
        return id;
    }
    void host(bool on) {
        g_server_world = on ? 0x1000 : 0;
        g_state = on ? KILN_SESSION_HOST : KILN_SESSION_NONE;
    }
    KilnResult set(const std::string& mod, const std::string& key, const std::string& value, std::string* why = nullptr) {
        char buf[200];
        std::memset(buf, 'x', sizeof buf);
        const KilnResult r = svc->set(kstr(mod), kstr(key), kstr(value), buf, sizeof buf);
        if (why) *why = buf;
        return r;
    }
    std::string get(const std::string& mod, const std::string& key, KilnResult* r = nullptr) {
        char buf[300];
        uint32_t n = 999;
        const KilnResult res = svc->get(kstr(mod), kstr(key), buf, sizeof buf, &n);
        if (r) *r = res;
        return res == KILN_OK ? std::string(buf, n) : std::string();
    }
    std::string ini(const std::string& id, const std::string& key) const {
        std::ifstream f(P.config / "emf" / (id + ".ini"));
        std::string line;
        while (std::getline(f, line))
            if (line.compare(0, key.size() + 1, key + "=") == 0) return line.substr(key.size() + 1);
        return "<none>";
    }
};

}  // namespace

TEST_CASE("the table: header, slots, one table for the life of the process") {
    const KilnEmfSettingsApi* t = settings_service();
    REQUIRE(t);
    CHECK(t->header.size == sizeof(KilnEmfSettingsApi));
    CHECK(t->header.version == KILN_EMF_SETTINGS_VERSION);
    CHECK(t->set);
    CHECK(t->get);
    CHECK(t->generation);
    CHECK(settings_service() == t);
    CHECK(std::string(KILN_EMF_SETTINGS_SERVICE) == "kiln.emf.settings");
    // the codes are the ones the managed side mirrors
    CHECK(KILN_EMF_SETTINGS_ERR_NOT_NUMBER == 200);
    CHECK(KILN_EMF_SETTINGS_ERR_SWITCH_KEY == 212);
}

TEST_CASE("set: the mod, the key and the arguments") {
    Fixture f;
    const std::string id = f.load("client");
    std::string why;
    CHECK(f.set("nomod" + id, "count", "3", &why) == KILN_ERR_NOT_FOUND);
    CHECK(why == "unknown mod");
    CHECK(f.set(id, "nokey", "3", &why) == KILN_EMF_SETTINGS_ERR_NO_SUCH_SETTING);
    CHECK(why == "no setting nokey");
    CHECK(f.set(id, "enabled", "0", &why) == KILN_EMF_SETTINGS_ERR_SWITCH_KEY);
    CHECK(f.set(id, "Enabled", "1", &why) == KILN_EMF_SETTINGS_ERR_SWITCH_KEY);
    CHECK(f.set(id, "", "1") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.set("", "count", "1") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.set(std::string(49, 'a'), "count", "1") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.set(id, std::string(49, 'a'), "1") == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->set(KilnStr{nullptr, 5}, kstr("count"), kstr("1"), nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->set(kstr(id), KilnStr{nullptr, 5}, kstr("1"), nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->set(kstr(id), kstr("count"), KilnStr{nullptr, 2}, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.get(id, "enabled") == "");  // nothing above changed a value
    CHECK(f.get(id, "count") == "5");
    // the mod's case is free, the key's own case is tried first, then any case
    CHECK(f.set("M" + id.substr(1), "count", "6") == KILN_OK);
    CHECK(f.set(id, "COUNT", "7") == KILN_OK);
    CHECK(f.get(id, "count") == "7");
    CHECK(f.set(id, "Mixed", "y") == KILN_OK);
    CHECK(f.get(id, "mixed") == "y");
}

TEST_CASE("set: the value of every type") {
    Fixture f;
    const std::string id = f.load("client");
    std::string why;
    // bool
    CHECK(f.set(id, "flag", "maybe", &why) == KILN_EMF_SETTINGS_ERR_NOT_SWITCH);
    CHECK(why == "a switch takes 1/0 (on/off)");
    CHECK(f.set(id, "flag", "On") == KILN_OK);
    CHECK(f.get(id, "flag") == "1");
    // numbers: refused, never clamped
    CHECK(f.set(id, "count", "abc", &why) == KILN_EMF_SETTINGS_ERR_NOT_NUMBER);
    CHECK(f.set(id, "count", "", &why) == KILN_EMF_SETTINGS_ERR_NOT_NUMBER);
    CHECK(f.set(id, "count", "2.5", &why) == KILN_EMF_SETTINGS_ERR_NOT_WHOLE);
    CHECK(f.set(id, "count", "0", &why) == KILN_EMF_SETTINGS_ERR_BELOW_MIN);
    CHECK(why == "below the minimum 1");
    CHECK(f.set(id, "count", "11", &why) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    CHECK(why == "above the maximum 10");
    CHECK(f.set(id, "free_int", "1e16", &why) == KILN_EMF_SETTINGS_ERR_OUT_OF_RANGE);
    CHECK(f.set(id, "free_int", "-1000000000000001", &why) == KILN_EMF_SETTINGS_ERR_OUT_OF_RANGE);
    CHECK(f.set(id, "free_int", "999999999999999") == KILN_OK);
    CHECK(f.get(id, "count") == "5");
    CHECK(f.set(id, "count", " 10 ") == KILN_OK);
    CHECK(f.get(id, "count") == "10");
    CHECK(f.set(id, "ratio", "1.5", &why) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    CHECK(f.set(id, "ratio", "0.25") == KILN_OK);
    CHECK(f.get(id, "ratio") == "0.25");
    // a slider snaps to its step from its minimum, then the bounds apply
    CHECK(f.set(id, "vol", "47") == KILN_OK);
    CHECK(f.get(id, "vol") == "45");
    CHECK(f.set(id, "vol", "103", &why) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    CHECK(f.set(id, "vol", "-3", &why) == KILN_EMF_SETTINGS_ERR_BELOW_MIN);  // -3 snaps to -5 first, then the minimum applies
}

TEST_CASE("set: choice, select, colour, key and text") {
    Fixture f;
    const std::string id = f.load("client");
    std::string why;
    CHECK(f.set(id, "pick", "3", &why) == KILN_EMF_SETTINGS_ERR_NOT_CHOICE);
    CHECK(f.set(id, "pick", "-1", &why) == KILN_EMF_SETTINGS_ERR_NOT_CHOICE);
    CHECK(f.set(id, "pick", "1.5", &why) == KILN_EMF_SETTINGS_ERR_NOT_CHOICE);
    CHECK(f.set(id, "pick", "nope", &why) == KILN_EMF_SETTINGS_ERR_NOT_CHOICE);
    CHECK(f.set(id, "pick", "HIGH") == KILN_OK);
    CHECK(f.get(id, "pick") == "2");
    CHECK(f.set(id, "pick", "0") == KILN_OK);
    CHECK(f.get(id, "pick") == "0");
    CHECK(f.set(id, "kind", "c", &why) == KILN_EMF_SETTINGS_ERR_NOT_OPTION);
    CHECK(f.set(id, "kind", "beta") == KILN_OK);
    CHECK(f.get(id, "kind") == "b");
    CHECK(f.set(id, "tint", "red", &why) == KILN_EMF_SETTINGS_ERR_NOT_COLOR);
    CHECK(f.set(id, "tint", "#12345", &why) == KILN_EMF_SETTINGS_ERR_NOT_COLOR);
    CHECK(f.set(id, "tint", "#12345g", &why) == KILN_EMF_SETTINGS_ERR_NOT_COLOR);
    CHECK(f.set(id, "tint", "#ABC") == KILN_OK);
    CHECK(f.get(id, "tint") == "#aabbcc");
    CHECK(f.set(id, "hotkey", "F3") == KILN_OK);
    CHECK(f.get(id, "hotkey") == "F3");
    CHECK(f.set(id, "hotkey", "F3\nF4", &why) == KILN_EMF_SETTINGS_ERR_LINE_BREAK);
    CHECK(f.set(id, "hotkey", std::string(257, 'k'), &why) == KILN_EMF_SETTINGS_ERR_TOO_LONG);
    CHECK(f.set(id, "note", "line\rbreak", &why) == KILN_EMF_SETTINGS_ERR_LINE_BREAK);
    CHECK(f.set(id, "note", std::string("a\0b", 3), &why) == KILN_EMF_SETTINGS_ERR_LINE_BREAK);
    CHECK(f.set(id, "note", std::string(33, 'n'), &why) == KILN_EMF_SETTINGS_ERR_TOO_LONG);  // maxLength 8 x 4 bytes
    CHECK(f.set(id, "note", std::string(5000, 'n'), &why) == KILN_EMF_SETTINGS_ERR_TOO_LONG);
    CHECK(f.set(id, "note", "say \"hi\"  twice") == KILN_OK);  // no command line rules: quotes and spaces are kept
    CHECK(f.get(id, "note") == "say \"hi\"  twice");
    CHECK(f.set(id, "note", "") == KILN_OK);  // a text may be emptied
    CHECK(f.get(id, "note") == "");
    CHECK(f.set(id, "note", "x\r") == KILN_OK);  // trailing white space is trimmed as it always was
    CHECK(f.get(id, "note") == "x");
}

TEST_CASE("service lifecycle: only loaded and script mods are available until shutdown") {
    Fixture f;
    const auto loaded = f.load("client");
    const auto script = f.load("client", "lua", EMF_MOD_SCRIPT);
    const auto pending = f.load("client", "wait", EMF_MOD_PENDING);
    const auto disabled = f.load("client", "off", EMF_MOD_DISABLED);
    const auto failed = f.load("client", "fail", EMF_MOD_FAILED);
    const auto rejected = f.load("client", "skip", EMF_MOD_REJECTED);
    CHECK(f.set(loaded, "count", "7") == KILN_OK);
    CHECK(f.set(script, "count", "8") == KILN_OK);
    auto unavailable = [&](const std::string& id) {
        KilnResult r;
        const auto before = f.svc->generation();
        f.get(id, "count", &r);
        CHECK(r == KILN_ERR_NOT_FOUND);
        CHECK(f.set(id, "count", "4") == KILN_ERR_NOT_FOUND);
        CHECK(f.svc->generation() == before);
    };
    for (const auto& id : {pending, disabled, failed, rejected}) unavailable(id);
    settings_service_sync(false);
    unavailable(loaded);
    unavailable(script);
    CHECK(f.ini(loaded, "count") == "7");
    CHECK(f.ini(script, "count") == "8");
}

TEST_CASE("session: a retained world address is not an active hosting session") {
    Fixture f;
    const auto server = f.load("server");
    f.host(true);
    CHECK(f.set(server, "count", "6") == KILN_OK);
    // A paused host keeps its state even without new steps. The fallback after a world ends
    // can keep the last pointer while the core reports NONE or REMOTE.
    CHECK(f.set(server, "count", "7") == KILN_OK);
    g_state = KILN_SESSION_NONE;
    CHECK(f.set(server, "count", "3") == KILN_ERR_UNAVAILABLE);
    g_state = KILN_SESSION_REMOTE;
    CHECK(f.set(server, "count", "4") == KILN_ERR_UNAVAILABLE);
    CHECK(f.get(server, "count") == "7");
    f.host(true);
    CHECK(f.set(server, "count", "9") == KILN_OK);
}

TEST_CASE("service set consumes an entire length-delimited number") {
    Fixture f;
    const auto id = f.load("client");
    CHECK(f.set(id, "count", std::string("3\0x", 3)) == KILN_EMF_SETTINGS_ERR_NOT_NUMBER);
    CHECK(f.get(id, "count") == "5");
}

TEST_CASE("set: the lock follows the mod's side and the hosted world") {
    Fixture f;
    const std::string client = f.load("client"), server = f.load("server"), both = f.load("both"), none = f.load("");
    const uint32_t before = f.svc->generation();
    std::string why;
    // no server world here: a main menu, a loading screen, a guest
    CHECK(f.set(client, "count", "3") == KILN_OK);
    CHECK(f.set(server, "count", "3", &why) == KILN_ERR_UNAVAILABLE);
    CHECK(why.rfind("locked", 0) == 0);
    CHECK(f.set(both, "count", "3") == KILN_ERR_UNAVAILABLE);
    CHECK(f.set(none, "count", "3") == KILN_ERR_UNAVAILABLE);
    CHECK(f.get(server, "count") == "5");
    CHECK(f.get(client, "count") == "3");
    CHECK(f.svc->generation() == before + 1);
    // locked comes before the value's own check, the key's existence before the lock
    CHECK(f.set(server, "count", "99") == KILN_ERR_UNAVAILABLE);
    CHECK(f.set(server, "nokey", "1") == KILN_EMF_SETTINGS_ERR_NO_SUCH_SETTING);
    CHECK(f.set(client, "count", "99") == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    // a server world runs here (hosted, also paused: the pointer stays)
    f.host(true);
    CHECK(f.set(server, "count", "4") == KILN_OK);
    CHECK(f.set(both, "count", "4") == KILN_OK);
    CHECK(f.set(none, "count", "4") == KILN_OK);
    CHECK(f.set(client, "count", "4") == KILN_OK);
    f.host(false);
    CHECK(f.set(server, "count", "6") == KILN_ERR_UNAVAILABLE);
    CHECK(f.get(server, "count") == "4");
    // a session the core cannot report (a faulted world tick): nothing counts as hosted
    f.host(true);
    g_session_ok = false;
    CHECK(f.set(server, "count", "6") == KILN_ERR_UNAVAILABLE);
    CHECK(f.set(client, "count", "6") == KILN_OK);
    g_session_ok = true;
    // an older core without session(): the same
    g_fake_api.size = offsetof(KilnApi, session);
    CHECK(f.set(server, "count", "6") == KILN_ERR_UNAVAILABLE);
    g_fake_api.size = sizeof g_fake_api;
    g_api = nullptr;
    CHECK(f.set(server, "count", "6") == KILN_ERR_UNAVAILABLE);
    CHECK(f.set(client, "count", "7") == KILN_OK);
    g_api = &g_fake_api;
    // a dedicated server is always the host
    g_side = KILN_SIDE_SERVER;
    g_server_world = 0;
    CHECK(f.set(server, "count", "8") == KILN_OK);
    CHECK(f.set(none, "count", "9") == KILN_OK);
}

TEST_CASE("set: the value is stored, written, announced and the same value is no change") {
    Fixture f;
    const std::string id = f.load("client");
    const uint32_t g0 = f.svc->generation();
    CHECK(f.ini(id, "count") == "5");
    CHECK(f.set(id, "count", "8") == KILN_OK);
    CHECK(f.ini(id, "count") == "8");  // the disk thread runs inline in this test
    CHECK(f.table.setting_int(id.c_str(), "count", -1) == 8);  // a mod reads what the menu set
    CHECK(g_seen.empty());                                    // a watcher hears of it at the next step
    settings_after_step(nullptr, EMF_WORLD_CLIENT);
    REQUIRE(g_seen.size() == 1);
    CHECK(g_seen[0].first == id);
    CHECK(g_seen[0].second == "count");
    CHECK(f.svc->generation() == g0 + 1);
    CHECK(f.set(id, "count", "8") == KILN_OK);  // already so: no write, no watcher, no new generation
    CHECK(f.set(id, "count", " 8.0 ") == KILN_OK);  // the same number written otherwise
    settings_after_step(nullptr, EMF_WORLD_CLIENT);
    CHECK(g_seen.size() == 1);
    CHECK(f.svc->generation() == g0 + 1);
}

TEST_CASE("set: the why buffer") {
    Fixture f;
    const std::string id = f.load("client");
    char buf[8];
    std::memset(buf, 'x', sizeof buf);
    CHECK(f.svc->set(kstr(id), kstr("count"), kstr("99"), buf, sizeof buf) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    CHECK(std::string(buf) == "above t");  // cut, with a NUL
    std::memset(buf, 'x', sizeof buf);
    CHECK(f.svc->set(kstr(id), kstr("count"), kstr("9"), buf, sizeof buf) == KILN_OK);
    CHECK(buf[0] == '\0');  // empty on success
    CHECK(f.svc->set(kstr(id), kstr("count"), kstr("99"), nullptr, 0) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    CHECK(f.svc->set(kstr(id), kstr("count"), kstr("99"), nullptr, 50) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    char one[1] = {'x'};
    CHECK(f.svc->set(kstr(id), kstr("count"), kstr("99"), one, 1) == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);
    CHECK(one[0] == '\0');
}

TEST_CASE("get: values, defaults, empty and not found") {
    Fixture f;
    const std::string id = f.load("server");
    KilnResult r;
    CHECK(f.get(id, "count", &r) == "5");
    CHECK(r == KILN_OK);
    CHECK(f.get(id, "hotkey") == "F5");
    CHECK(f.get(id, "tint") == "#112233");
    CHECK(f.get(id, "note", &r) == "");  // declared and empty: OK, not NOT_FOUND
    CHECK(r == KILN_OK);
    f.get(id, "nokey", &r);
    CHECK(r == KILN_ERR_NOT_FOUND);
    f.get("nomod" + id, "count", &r);
    CHECK(r == KILN_ERR_NOT_FOUND);
    f.get(id, "enabled", &r);
    CHECK(r == KILN_ERR_NOT_FOUND);  // the mod's switch is not served here
    f.get(id, "ENABLED", &r);
    CHECK(r == KILN_ERR_NOT_FOUND);
    CHECK(f.get("M" + id.substr(1), "COUNT") == "5");
    // get is not locked: a server mod's value can be read anywhere
    CHECK(f.get(id, "count") == "5");
}

TEST_CASE("get: the buffer") {
    Fixture f;
    const std::string id = f.load("client");
    REQUIRE(f.set(id, "note", "abcdef") == KILN_OK);
    char buf[16];
    uint32_t n = 0;
    std::memset(buf, 'x', sizeof buf);
    CHECK(f.svc->get(kstr(id), kstr("note"), buf, sizeof buf, &n) == KILN_OK);
    CHECK(n == 6);
    CHECK(std::string(buf) == "abcdef");  // a NUL follows when it fits
    std::memset(buf, 'x', sizeof buf);
    CHECK(f.svc->get(kstr(id), kstr("note"), buf, 6, &n) == KILN_OK);  // an exact fit has no NUL
    CHECK(n == 6);
    CHECK(std::string(buf, 7) == "abcdefx");
    std::memset(buf, 'x', sizeof buf);
    n = 0;
    CHECK(f.svc->get(kstr(id), kstr("note"), buf, 5, &n) == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(n == 6);  // the length needed
    CHECK(std::string(buf, 6) == "xxxxxx");  // untouched
    n = 0;
    CHECK(f.svc->get(kstr(id), kstr("note"), nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(n == 6);
    // an empty value fits any buffer, even none
    REQUIRE(f.set(id, "note", "") == KILN_OK);
    n = 9;
    CHECK(f.svc->get(kstr(id), kstr("note"), nullptr, 0, &n) == KILN_OK);
    CHECK(n == 0);
    std::memset(buf, 'x', sizeof buf);
    CHECK(f.svc->get(kstr(id), kstr("note"), buf, 1, &n) == KILN_OK);
    CHECK(n == 0);
    CHECK(buf[0] == '\0');
    // arguments
    CHECK(f.svc->get(kstr(id), kstr("note"), buf, sizeof buf, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->get(kstr(id), kstr("note"), nullptr, 4, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->get(kstr(""), kstr("note"), buf, sizeof buf, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->get(kstr(id), kstr(""), buf, sizeof buf, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(f.svc->get(KilnStr{nullptr, 3}, kstr("note"), buf, sizeof buf, &n) == KILN_ERR_INVALID_ARGUMENT);
}

TEST_CASE("generation: moves by one on a real change, from any path, and only then") {
    Fixture f;
    const std::string id = f.load("client");
    const char* mod = id.c_str();
    uint32_t g = f.svc->generation();
    auto moved = [&](int by) {
        const uint32_t now = f.svc->generation();
        const bool ok = now == g + static_cast<uint32_t>(by);
        g = now;
        return ok;
    };
    CHECK(f.set(id, "count", "6") == KILN_OK);
    CHECK(moved(1));
    CHECK(f.set(id, "count", "6") == KILN_OK);  // the same
    CHECK(moved(0));
    CHECK(f.set(id, "count", "60") == KILN_EMF_SETTINGS_ERR_ABOVE_MAX);  // refused
    CHECK(f.set(id, "nokey", "1") == KILN_EMF_SETTINGS_ERR_NO_SUCH_SETTING);
    CHECK(moved(0));
    CHECK(f.table.setting_set(mod, "count", "7"));  // a mod's own setting_set
    CHECK(moved(1));
    CHECK(f.table.setting_set(mod, "count", "7"));
    CHECK_FALSE(f.table.setting_set(mod, "count", "70"));
    CHECK(moved(0));
    std::string why;
    CHECK(settings_set_text(mod, "count", "8", &why));  // the `set` command's path
    CHECK(moved(1));
    CHECK(f.table.setting_set(mod, "enabled", "0"));  // the switch changes the stored value too
    CHECK(moved(1));
    CHECK(f.table.setting_set(mod, "enabled", "0"));
    CHECK(moved(0));
    EmfSettingDef d{};
    d.size = sizeof d;
    d.key = "late";
    d.type = EMF_SETTING_INT;
    d.default_value = "3";
    CHECK(f.table.setting_declare(mod, &d));  // a declaration: get may now answer where it did not
    CHECK(moved(1));
    CHECK(f.get(id, "late") == "3");
    // what a refused set because of the lock does
    const std::string server = f.load("server");
    g = f.svc->generation();
    CHECK(f.set(server, "count", "9") == KILN_ERR_UNAVAILABLE);
    CHECK(moved(0));
}

TEST_CASE("threads: set, get and generation together") {
    Fixture f;
    const std::string id = f.load("client");
    const std::string keys[] = {"count", "free_int", "note", "hotkey"};
    constexpr int kRounds = 300;
    const uint32_t g0 = f.svc->generation();
    std::atomic<int> bad{0}, sets_ok{0};
    std::atomic<bool> stop{false};
    std::vector<std::thread> setters;
    for (int t = 0; t < 4; ++t)
        setters.emplace_back([&, t] {
            for (int i = 0; i < kRounds; ++i) {
                // every value differs from the one before, so every set is a change
                const std::string v = keys[t] == "count" ? std::to_string(1 + (i % 2) * 9) : std::to_string(1000 * t + i + 1);
                if (f.svc->set(kstr(id), kstr(keys[t]), kstr(keys[t] == "free_int" || keys[t] == "count" ? v : "k" + v), nullptr, 0) == KILN_OK)
                    ++sets_ok;
                else
                    ++bad;
            }
        });
    std::vector<std::thread> readers;
    for (int t = 0; t < 3; ++t)
        readers.emplace_back([&, t] {
            uint32_t last = 0;
            while (!stop) {
                char buf[64];
                uint32_t n = 0;
                if (f.svc->get(kstr(id), kstr(keys[t % 4]), buf, sizeof buf, &n) != KILN_OK) ++bad;
                const uint32_t g = f.svc->generation();
                if (g < last) ++bad;  // never goes back
                last = g;
            }
        });
    std::thread pump([&] {
        while (!stop) settings_after_step(nullptr, EMF_WORLD_CLIENT);
    });
    for (auto& s : setters) s.join();
    stop = true;
    for (auto& r : readers) r.join();
    pump.join();
    CHECK(bad == 0);
    CHECK(sets_ok == 4 * kRounds);
    CHECK(f.svc->generation() == g0 + 4 * kRounds);
    CHECK(f.get(id, "count") == "10");  // the last of 300 rounds is odd: 1 + 9
    CHECK(f.get(id, "free_int") == std::to_string(1000 * 1 + kRounds));
}
