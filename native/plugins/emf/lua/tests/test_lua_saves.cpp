// The save thread (Host::start_saves, save_writer.h): a world step does not wait for the disk because a script saves its
// world or player data, and nothing gets lost or mixed up. The disk here is the real write behind a gate and a delay.
#include <windows.h>

#include <doctest.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <fstream>
#include <functional>
#include <iterator>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#include "emf/storage.hpp"
#include "lua_host/host.h"
#include "lua_host/save_writer.h"

using emf::lua::Host;
using emf::lua::SaveHooks;

#include "lua_test_fake.h"

namespace {
struct Disk {
    std::mutex m;
    std::vector<std::string> writes;  // the texts, in the order they were written
    std::vector<std::string> log;     // the host's log lines (its thread writes some)
    std::atomic<int> delay_ms{0};
    std::atomic<bool> fails{false};
    HANDLE gate = CreateEventW(nullptr, TRUE, TRUE, nullptr);  // closed: every write waits
    ~Disk() { CloseHandle(gate); }
    size_t count() {
        std::lock_guard<std::mutex> l(m);
        return writes.size();
    }
    int said(const std::string& part) {
        std::lock_guard<std::mutex> l(m);
        int n = 0;
        for (const auto& s : log) n += s.find(part) != std::string::npos;
        return n;
    }
};
Disk* g_disk = nullptr;

bool slow_write(const std::wstring& file, const std::string& text) {
    WaitForSingleObject(g_disk->gate, 10000);
    if (const int d = g_disk->delay_ms) Sleep(static_cast<DWORD>(d));
    {
        std::lock_guard<std::mutex> l(g_disk->m);
        g_disk->writes.push_back(text);
    }
    return !g_disk->fails && emf::WorldFile::write_file(file, text);
}
void disk_log(const char* mod, const char* fmt, ...) {
    char b[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    std::lock_guard<std::mutex> l(g_disk->m);
    g_disk->log.push_back(std::string("[") + mod + "] " + b);
}

std::string on_disk(const std::wstring& path) {
    std::ifstream f(path, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
}

double ms_of(const std::function<void()>& what) {
    const auto start = std::chrono::steady_clock::now();
    what();
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count();
}

// A script that saves when told to, a hosted world in slot 1, and the slow disk.
struct SaveRig : Rig {
    Disk disk;
    std::wstring config, world_file, players_file;
    Host host;
    static constexpr const char* kCode =
        "emf.on_world_data(function(w, text) emf.hud('got', '[' .. text .. ']') end)\n"
        "emf.on_tick(function(w)\n"
        "  if next_world then said_world = tostring(emf.save_world_data(next_world)); next_world = nil end\n"
        "end)\n"
        "emf.command('soon', '', function(w, args) next_world = args[1] end)\n"
        "emf.command('save', '', function(w, args) emf.reply(tostring(emf.save_world_data(args[1] or ''))) end)\n"
        "emf.command('many', '', function(w, args)\n"
        "  for i = 1, tonumber(args[1]) do emf.save_world_data('n=' .. i) emf.save_player_data('0xaa', 'p=' .. i) end\n"
        "end)\n"
        "emf.command('pset', '', function(w, args) emf.reply(tostring(emf.save_player_data(args[1], args[2] or ''))) end)\n"
        "emf.command('pget', '', function(w, args) emf.reply(tostring(emf.player_data(args[1]))) end)\n";
    explicit SaveRig(const wchar_t* name)
        : Rig(name), config(dir + L"\\..\\config"), world_file(config + L"\\keeper\\0001.txt"),
          players_file(config + L"\\keeper\\0001.players.txt"), host((g_disk = &disk, api.log = &disk_log, &api), dir) {
        add_script(dir, "keeper", kCode);
        for (const auto& f : {world_file, players_file, config + L"\\keeper\\0002.txt"}) DeleteFileW(f.c_str());
        host.set_file_write(&slow_write);
        host.load_all();
    }
    ~SaveRig() {
        SetEvent(disk.gate);
        host.stop_saves(20000);
    }
    void load(uint16_t slot) {
        fire_load(slot);
        host.tick(kServer);
    }
    std::string reply(const std::string& line) {
        run_command(line);
        return fake.replies.empty() ? "" : fake.replies.back();
    }
};
}  // namespace

TEST_CASE("world file: a C++ caller still writes before returning and sees a refused rename immediately") {
    Rig r(L"saves_sdk");
    emf::WorldFile file("keeper");
    file.set_dir(r.dir + L"\\..\\config\\keeper");
    REQUIRE(file.attach(&r.api));
    fire_load(1);
    REQUIRE(file.poll([](const std::string&) {}));
    REQUIRE(file.save("one"));
    CHECK(on_disk(file.path()) == "one");
    REQUIRE(file.save_player(1, "hp"));
    CHECK(on_disk(file.players_path()) == "emf players 1\n0x0000000000000001 2\nhp\n");
    HANDLE held = CreateFileW(file.path().c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    REQUIRE(held != INVALID_HANDLE_VALUE);
    CHECK_FALSE(file.save("two"));
    CloseHandle(held);
    CHECK(file.text() == "one");
    CHECK(on_disk(file.path()) == "one");
    CHECK(file.save("two"));
    CHECK(on_disk(file.path()) == "two");
}

TEST_CASE("lua saves: deleting a player and switching off the script keep the newest complete players file") {
    SaveRig r(L"saves_delete");
    REQUIRE(r.host.start_saves());
    r.load(1);
    CHECK(r.reply("keeper.pset 0xaa old") == "true");
    REQUIRE(r.host.flush_saves(5000) == 0u);
    ResetEvent(r.disk.gate);
    CHECK(r.reply("keeper.pset 0xbb stay") == "true");
    CHECK(r.reply("keeper.pset 0xaa") == "true");
    r.load(1);
    CHECK(r.reply("keeper.pget 0xAA") == "");
    CHECK(r.reply("keeper.pget 0xbb") == "stay");
    CHECK(r.reply("keeper.pset 0xAA back") == "true");
    CHECK(r.reply("keeper.pget 0xaa") == "back");
    r.fake.session = 2;
    r.load(2);
    CHECK(r.reply("keeper.pset 0xaa other") == "true");
    r.fake.mods.front().status = EMF_MOD_DISABLED;
    r.host.check_reload_now();
    CHECK(r.disk.said("stopped: the core did not load it") == 1);
    SetEvent(r.disk.gate);
    CHECK(r.host.flush_saves(5000) == 0u);
    CHECK(on_disk(r.players_file) == "emf players 1\n0x00000000000000aa 4\nback\n0x00000000000000bb 4\nstay\n");
    CHECK(on_disk(r.config + L"\\keeper\\0002.players.txt") == "emf players 1\n0x00000000000000aa 5\nother\n");
}

TEST_CASE("lua saves: a world step does not wait for the disk, and the text arrives") {
    SaveRig r(L"saves_step");
    REQUIRE(r.host.start_saves());
    r.load(1);
    r.disk.delay_ms = 500;
    r.run_command("keeper.soon kills=3");
    CHECK(ms_of([&] { r.host.tick(kServer); }) < 400.0);  // the script saves in here
    CHECK(ms_of([&] { CHECK(r.reply("keeper.pset 0xaa hp=5") == "true"); }) < 400.0);
    CHECK(on_disk(r.world_file).empty());  // not yet
    CHECK(r.host.flush_saves(10000) == 0u);
    CHECK(on_disk(r.world_file) == "kills=3");
    CHECK(on_disk(r.players_file) == "emf players 1\n0x00000000000000aa 4\nhp=5\n");
}

TEST_CASE("lua saves: a late callback after world stop cannot overwrite the previous world") {
    SaveRig r(L"saves_closed");
    REQUIRE(r.host.start_saves());
    r.load(1);
    CHECK(r.reply("keeper.save home") == "true");
    CHECK(r.reply("keeper.pset 0xaa home") == "true");
    REQUIRE(r.host.flush_saves(5000, true) == 0u);  // the server world stops
    // The core still reports the old session number until a new server world starts. Less than 2 s has passed.
    r.host.tick(kClient);
    CHECK(r.reply("keeper.save wrong") == "false");
    CHECK(r.reply("keeper.pset 0xaa wrong") == "false");
    CHECK(r.reply("keeper.pget 0xaa") == "nil");
    r.fake.session = 2;
    r.load(2);
    CHECK(r.reply("keeper.save next") == "true");
    CHECK(r.reply("keeper.pset 0xaa next") == "true");
    REQUIRE(r.host.flush_saves(5000) == 0u);
    CHECK(on_disk(r.world_file) == "home");
    CHECK(on_disk(r.players_file) == "emf players 1\n0x00000000000000aa 4\nhome\n");
    CHECK(on_disk(r.config + L"\\keeper\\0002.txt") == "next");
}

TEST_CASE("lua saves: 200 saves in a row: the last text is on the disk, and few writes were made") {
    SaveRig r(L"saves_many");
    REQUIRE(r.host.start_saves());
    r.load(1);
    r.disk.delay_ms = 100;
    CHECK(ms_of([&] { r.run_command("keeper.many 200"); }) < 1000.0);
    CHECK(r.host.flush_saves(10000) == 0u);
    CHECK(on_disk(r.world_file) == "n=200");
    CHECK(on_disk(r.players_file) == "emf players 1\n0x00000000000000aa 5\np=200\n");
    CHECK(r.disk.count() < 30u);  // 400 saves, one waiting text per file
}

TEST_CASE("lua saves: a failed write is kept and tried again; the log says it once, and save answers false meanwhile") {
    SaveRig r(L"saves_fail");
    SaveHooks quick;
    quick.retry_ms = 20;
    quick.retry_max_ms = 40;
    REQUIRE(r.host.start_saves(&quick));
    r.load(1);
    CHECK(r.reply("keeper.save one") == "true");
    CHECK(r.host.flush_saves(5000) == 0u);
    r.disk.fails = true;
    ResetEvent(r.disk.gate);
    CHECK(r.reply("keeper.save two") == "true");  // taken over: nobody knows yet
    SetEvent(r.disk.gate);
    CHECK(r.host.flush_saves(5000) == 1u);  // three failed tries end the wait, not the tries
    CHECK(r.reply("keeper.save two") == "false");
    CHECK(r.reply("keeper.save three") == "false");  // taken over all the same
    ResetEvent(r.disk.gate);
    CHECK(r.reply("keeper.pset 0xaa hp=5") == "true");  // another file
    SetEvent(r.disk.gate);
    CHECK(r.host.flush_saves(5000) == 2u);
    CHECK(r.reply("keeper.pset 0xaa hp=5") == "false");
    CHECK(r.disk.said("0001.txt: its newest data is kept and tried again") == 1);
    CHECK(r.disk.said("0001.players.txt: its newest data is kept and tried again") == 1);
    CHECK(on_disk(r.world_file) == "one");  // whole, the last one that worked
    r.disk.fails = false;
    for (int i = 0; i < 500 && (on_disk(r.world_file) != "three" || on_disk(r.players_file).empty()); ++i) Sleep(10);
    CHECK(on_disk(r.world_file) == "three");  // by itself, no save needed
    CHECK(r.host.flush_saves(5000) == 0u);
    CHECK(r.reply("keeper.save three") == "true");
    CHECK(r.reply("keeper.pset 0xaa hp=5") == "true");
}

TEST_CASE("lua saves: reading a file whose newest text still waits gives that text: the same world again, another and "
          "back, a reload, the menu and in again") {
    SaveRig r(L"saves_read");
    REQUIRE(r.host.start_saves());
    r.load(1);
    CHECK(r.reply("keeper.save old") == "true");
    CHECK(r.reply("keeper.pset 0xaa old") == "true");
    REQUIRE(r.host.flush_saves(5000) == 0u);
    ResetEvent(r.disk.gate);  // the disk stands still from here
    CHECK(r.reply("keeper.save new") == "true");
    CHECK(r.reply("keeper.pset 0xaa new") == "true");
    const auto newest = [&](const char* when) {
        CAPTURE(when);
        CHECK(r.fake.hud["keeper.got"] == "[new]");
        CHECK(r.reply("keeper.pget 0xaa") == "new");
        CHECK(on_disk(r.world_file) == "old");
        r.fake.hud.clear();
    };
    r.fake.hud.clear();
    r.load(1);
    newest("the same world loaded again in the same session");
    r.fake.session = 2;
    r.load(2);
    CHECK(r.fake.hud["keeper.got"] == "[]");  // the other world has its own data
    CHECK(r.reply("keeper.pget 0xaa").empty());
    r.fake.session = 3;
    r.load(1);
    newest("back from another world, or in again from the menu");
    Sleep(20);
    write(r.dir + L"\\keeper\\main.lua", std::string(SaveRig::kCode) + "-- changed\n");
    r.host.check_reload_now();
    r.host.tick(kServer);
    newest("the mod reloaded");
    SetEvent(r.disk.gate);
    CHECK(r.host.flush_saves(10000) == 0u);
    CHECK(on_disk(r.world_file) == "new");
    CHECK(on_disk(r.players_file) == "emf players 1\n0x00000000000000aa 3\nnew\n");
}

TEST_CASE("lua saves: stop writes everything that waits, but not for ever; a save after it is written at once") {
    SaveRig r(L"saves_stop");
    REQUIRE(r.host.start_saves());
    r.load(1);
    r.disk.delay_ms = 200;
    CHECK(r.reply("keeper.save last") == "true");
    CHECK(r.reply("keeper.pset 0xaa last") == "true");
    CHECK(r.host.stop_saves(10000) == 0u);
    CHECK(on_disk(r.world_file) == "last");
    CHECK(on_disk(r.players_file) == "emf players 1\n0x00000000000000aa 4\nlast\n");
    CHECK(r.reply("keeper.save later") == "true");
    CHECK(on_disk(r.world_file) == "later");

    SaveRig stuck(L"saves_stuck");
    REQUIRE(stuck.host.start_saves());
    stuck.load(1);
    ResetEvent(stuck.disk.gate);
    CHECK(stuck.reply("keeper.save late") == "true");
    size_t left = 0;
    CHECK(ms_of([&] { left = stuck.host.stop_saves(200); }) < 2000.0);
    CHECK(left == 1u);
    SetEvent(stuck.disk.gate);  // the process still lives: the thread goes on
    for (int i = 0; i < 500 && on_disk(stuck.world_file) != "late"; ++i) Sleep(10);
    CHECK(on_disk(stuck.world_file) == "late");
}

TEST_CASE("lua saves: a thread that cannot start: every save is written at once, and a failed one answers false") {
    SaveRig r(L"saves_nothread");
    SaveHooks none;
    none.spawn = [](std::function<void()>) -> std::thread { throw std::runtime_error("no thread"); };
    CHECK_FALSE(r.host.start_saves(&none));
    r.load(1);
    CHECK(r.reply("keeper.save now") == "true");
    CHECK(on_disk(r.world_file) == "now");
    r.disk.fails = true;
    CHECK(r.reply("keeper.save never") == "false");
    CHECK(r.reply("keeper.save never") == "false");
    CHECK(r.disk.said("(further failures for it are not logged)") == 1);
    r.disk.fails = false;
    CHECK(r.reply("keeper.save never") == "true");
    CHECK(on_disk(r.world_file) == "never");
    CHECK(r.host.flush_saves(100) == 0u);
}

TEST_CASE("lua saves: with the thread too, a save is refused before the world's data came, in no world and when too big") {
    SaveRig r(L"saves_rules");
    REQUIRE(r.host.start_saves());
    CHECK(r.reply("keeper.save early") == "false");
    r.load(1);
    CHECK(r.reply("keeper.pset 0xaa " + std::string(16385, 'x')) == "false");
    CHECK(r.disk.said("a player's data over 16384 bytes was not saved") == 1);
    CHECK(r.reply("keeper.pset 0x0 x") == "false");
    r.fake.session = 2;  // another world runs, its data has not come
    CHECK(r.reply("keeper.save wrong-world") == "false");
    CHECK(r.host.flush_saves(5000) == 0u);
    CHECK(r.disk.count() == 0u);
}

TEST_CASE("lua saves: a write over the slow limit is named in the log, at most once a minute") {
    SaveRig r(L"saves_slow");
    SaveHooks quick;
    quick.slow_ms = 30;
    REQUIRE(r.host.start_saves(&quick));
    r.load(1);
    r.disk.delay_ms = 60;
    for (const char* t : {"a", "b"}) {
        CHECK(r.reply(std::string("keeper.save ") + t) == "true");
        for (int i = 0; i < 500 && on_disk(r.world_file) != t; ++i) Sleep(10);
    }
    CHECK(r.host.flush_saves(5000) == 0u);
    CHECK(r.disk.said("[lua] disk: writing keeper's 0001.txt took") == 1);
    CHECK(r.disk.said("on the Lua host's own thread (the disk is slow; the game did not wait)") == 1);
}

namespace {
std::atomic<int> g_looks{0}, g_look_ms{0}, g_look_stops_at{0};
DWORD g_step_thread = 0;
HANDLE g_look_gate = nullptr;
void slow_look() {
    if (GetCurrentThreadId() != g_step_thread && ++g_looks == g_look_stops_at) WaitForSingleObject(g_look_gate, 10000);
    Sleep(static_cast<DWORD>(g_look_ms.load()));
}
}  // namespace

TEST_CASE("lua saves: the look whether a script's files changed does not hold a step either, and the script reloads") {
    SaveRig r(L"saves_look");
    r.host.set_before_look(&slow_look);
    g_step_thread = GetCurrentThreadId();
    g_look_stops_at = 0;
    g_look_ms = 500;
    CHECK(ms_of([&] { r.host.tick(kServer); }) > 400.0);  // no thread: the step looks itself, once a second
    REQUIRE(r.host.start_saves());
    Sleep(20);
    write(r.dir + L"\\keeper\\main.lua", std::string(SaveRig::kCode) + "-- changed\n");
    double longest = 0;
    for (int i = 0; i < 500 && !r.disk.said("reloaded (its files changed)"); ++i) {
        longest = (std::max)(longest, ms_of([&] { r.host.tick(kServer); }));
        Sleep(10);
    }
    CHECK(r.disk.said("reloaded (its files changed)") == 1);
    CHECK(longest < 400.0);
    g_look_ms = 0;
}

TEST_CASE("lua saves: a look from before a reload says nothing about the script after it") {
    Rig r(L"saves_oldlook");
    Disk disk;
    g_disk = &disk;
    r.api.log = &disk_log;
    add_script(r.dir, "first", "emf.log('here')\n");
    add_script(r.dir, "second", "emf.log('here')\n");
    Host host(&r.api, r.dir);
    host.load_all();
    host.set_before_look(&slow_look);
    g_step_thread = GetCurrentThreadId();
    g_look_ms = 0;
    g_looks = 0;
    g_look_stops_at = 2;
    g_look_gate = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    REQUIRE(host.start_saves());
    host.tick(kServer);  // asks for a look
    for (int i = 0; i < 500 && g_looks < 2; ++i) Sleep(10);
    REQUIRE(g_looks == 2);  // the first script's files were seen, then the disk stood still
    write(r.dir + L"\\first\\main.lua", "emf.log('changed')\n");
    host.check_reload_now();
    CHECK(disk.said("[first] reloaded (its files changed)") == 1);
    SetEvent(g_look_gate);
    for (int i = 0; i < 300 && g_looks < 4; ++i, Sleep(10)) host.tick(kServer);
    CHECK(g_looks >= 4);  // the old look was taken, a new one followed
    host.stop_saves(5000);
    CHECK(disk.said("[first] reloaded (its files changed)") == 1);
    CloseHandle(g_look_gate);
    g_look_gate = nullptr;
}

TEST_CASE("lua: the slow line names the emf call that took most of the step, and no call when the script itself was slow") {
    SaveRig r(L"slow_call");
    r.load(1);  // no save thread: the write is the step's
    r.disk.delay_ms = 120;
    r.run_command("keeper.soon x");
    r.host.tick(kServer);
    CHECK(r.disk.said("slow: keeper took ") == 1);
    CHECK(r.disk.said(" ms in one world step, most of it in one call of emf.save_world_data (said at most once a minute") == 1);
    r.disk.delay_ms = 0;
    Rig other(L"slow_script");
    other.api.log = &disk_log;
    add_script(other.dir, "spinner", "emf.on_tick(function(w)\n"
                                     "  local t = os.clock() while os.clock() - t < 0.12 do emf.session() end\n"
                                     "end)\n");
    Host host(&other.api, other.dir);
    host.load_all();
    host.tick(kServer);
    CHECK(r.disk.said("slow: spinner took ") == 1);
    CHECK(r.disk.said("most of it") == 1);
}
