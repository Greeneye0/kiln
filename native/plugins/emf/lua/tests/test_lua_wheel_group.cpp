// Lua host 1.9: wheel groups. Several mods publish their sections of a group; emf.wheel_group opens one wheel with all
// of them, and a pick runs only the owning mod's function, with the index into that mod's own labels.
#include <windows.h>

#include <doctest.h>

#include <string>
#include <vector>

#include "lua_host/host.h"
#include "lua_test_fake.h"

using emf::lua::Host;

namespace {
bool in_log(const Fake& f, const std::string& s) {
    for (const auto& x : f.log)
        if (x.find(s) != std::string::npos) return true;
    return false;
}
const char* kBeasts =
    "emf.wheel_section('summons', 'Beasts', {'Call Wolf'}, function(w, i) emf.log('beasts picked ' .. i) end)\n"
    "emf.command('clear', '', function() emf.wheel_section('summons', 'Beasts', {}) end)\n"
    "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('summons', 'Summons', 'B'))) end)\n";
const char* kUndead =
    "emf.wheel_section('summons', 'Undead', {'Raise', 'Spirits'}, function(w, i, l) emf.log('undead picked ' .. i .. ' ' .. tostring(l)) end)\n"
    "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('summons', 'Summons', 'V'))) end)\n";
}  // namespace

TEST_CASE("lua 1.9: two mods' sections open as one wheel; a pick runs the owner's function with its own index") {
    Rig r(L"wgroup");
    add_script(r.dir, "beasts", kBeasts);
    add_script(r.dir, "undead", kUndead);
    Host host(&r.api, r.dir);
    host.load_all();
    REQUIRE(host.status("undead") == "running");
    r.run_command("undead.open");
    CHECK(in_log(r.fake, "opened true"));
    REQUIRE(r.fake.wheels.size() == 1);
    const auto w = r.fake.wheels[0];
    CHECK(w.title == "Summons");
    CHECK(w.items == std::vector<std::string>{"Beasts: Call Wolf", "Undead: Raise", "Undead: Spirits"});
    CHECK(w.hold == 'V');
    w.cb(kClient, 2, w.user);  // the third item: Undead's second label
    CHECK(in_log(r.fake, "undead picked 2 Spirits"));  // the index into its own labels, and the label shown
    CHECK(!in_log(r.fake, "beasts picked"));
    // the other mod opens the same group with its own key; its pick reaches it
    r.run_command("beasts.open");
    REQUIRE(r.fake.wheels.size() == 2);
    CHECK(r.fake.wheels[1].hold == 'B');
    r.fake.wheels[1].cb(kClient, 0, r.fake.wheels[1].user);
    CHECK(in_log(r.fake, "beasts picked 1"));
    // a cancelled wheel calls nothing
    r.run_command("undead.open");
    r.fake.log.clear();
    r.fake.wheels[2].cb(kClient, -1, r.fake.wheels[2].user);
    CHECK(!in_log(r.fake, "picked"));
}

TEST_CASE("lua 1.9: one section shows its labels as they are; an empty list removes it; a reloaded mod's section is gone and an old pick is dropped") {
    Rig r(L"wgroup2");
    add_script(r.dir, "beasts", kBeasts);
    add_script(r.dir, "undead", kUndead);
    Host host(&r.api, r.dir);
    host.load_all();
    r.run_command("beasts.clear");
    r.run_command("undead.open");
    REQUIRE(r.fake.wheels.size() == 1);
    CHECK(r.fake.wheels[0].items == std::vector<std::string>{"Raise", "Spirits"});  // one section: no prefix
    // undead is reloaded with code that publishes nothing: its section is gone, and its old wheel's pick goes nowhere
    Sleep(20);
    write(r.dir + L"\\undead\\main.lua", "emf.log('undead v2')\n");
    host.check_reload_now();
    REQUIRE(host.status("undead") == "running");
    r.fake.log.clear();
    r.fake.wheels[0].cb(kClient, 0, r.fake.wheels[0].user);
    CHECK(!in_log(r.fake, "picked"));
    r.run_command("beasts.open");
    CHECK(in_log(r.fake, "opened false"));  // no section left
    CHECK(r.fake.wheels.size() == 1);
}

TEST_CASE("lua 1.9: a wheel opened before a mod reloads drops its pick, even when the reloaded mod publishes again") {
    Rig r(L"wgroup3");
    add_script(r.dir, "beasts", kBeasts);
    add_script(r.dir, "undead", kUndead);
    Host host(&r.api, r.dir);
    host.load_all();
    r.run_command("undead.open");
    REQUIRE(r.fake.wheels.size() == 1);
    Sleep(20);
    write(r.dir + L"\\undead\\main.lua",
          "emf.wheel_section('summons', 'Undead', {'Dismiss all', 'Raise'}, function(w, i, l) emf.log('v2 picked ' .. i .. ' ' .. tostring(l)) end)\n"
          "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('summons', 'Summons', 'V'))) end)\n");
    host.check_reload_now();
    REQUIRE(host.status("undead") == "running");
    r.fake.log.clear();
    r.fake.wheels[0].cb(kClient, 1, r.fake.wheels[0].user);  // "Undead: Raise" on the old wheel
    CHECK(!in_log(r.fake, "picked"));                          // not run as v2's "Dismiss all"
    r.run_command("undead.open");
    REQUIRE(r.fake.wheels.size() == 2);
    r.fake.wheels[1].cb(kClient, 1, r.fake.wheels[1].user);  // the new wheel works
    CHECK(in_log(r.fake, "v2 picked 1 Dismiss all"));
}

TEST_CASE("lua 1.9: a pick that raises pauses only its mod; its section leaves the wheel and the other mod's picks still work") {
    Rig r(L"wgroup4");
    add_script(r.dir, "beasts", kBeasts);
    add_script(r.dir, "undead",
               "emf.wheel_section('summons', 'Undead', {'Raise'}, function(w, i) error('broken pick') end)\n"
               "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('summons', 'Summons', 'V'))) end)\n");
    Host host(&r.api, r.dir);
    host.load_all();
    r.run_command("beasts.open");
    REQUIRE(r.fake.wheels.size() == 1);
    CHECK(r.fake.wheels[0].items.size() == 2);
    r.fake.wheels[0].cb(kClient, 1, r.fake.wheels[0].user);  // undead's pick raises
    CHECK(host.status("undead").find("paused") == 0);
    CHECK(host.status("beasts") == "running");
    r.run_command("beasts.open");
    REQUIRE(r.fake.wheels.size() == 2);
    CHECK(r.fake.wheels[1].items == std::vector<std::string>{"Call Wolf"});  // the paused mod's section is gone
    r.fake.wheels[1].cb(kClient, 0, r.fake.wheels[1].user);
    CHECK(in_log(r.fake, "beasts picked 1"));
}

// ---- lua 1.44 (kiln#407): sub-entries, shown as outer rings where the core's wheel has them ----
namespace {
const char* kBeasts2 =
    "emf.wheel_section('summons', 'Beasts', {{label = 'Wolf (out)', 'Dismiss', 'Attack'}, 'Bear'},\n"
    "  function(w, i, l, p) emf.log('beasts picked ' .. i .. ' ' .. l .. ' [' .. table.concat(p, ',') .. ']') end)\n"
    "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('summons', 'Summons', 'B'))) end)\n"
    "emf.command('rings', '', function() local n, shown = emf.wheel_rings() emf.log('rings ' .. n .. ' shown ' .. tostring(shown)) end)\n";
const char* kUndead2 =
    "emf.wheel_section('summons', 'Undead', {'Raise', 'Spirits'}, function(w, i, l, p) emf.log('undead picked ' .. i .. ' ' .. l .. ' [' .. table.concat(p, ',') .. ']') end)\n";
}  // namespace

TEST_CASE("lua 1.44: with rings, two sections open as a first ring of their titles; a pick gives the index, the label and the path") {
    Rig r(L"wgroup5");
    WheelRings rings;
    add_script(r.dir, "beasts", kBeasts2);
    add_script(r.dir, "undead", kUndead2);
    Host host(&r.api, r.dir);
    host.load_all();
    REQUIRE(host.status("beasts") == "running");
    r.run_command("beasts.rings");
    CHECK(in_log(r.fake, "rings 3 shown true"));
    g_fake_rings_shown = false;  // the player's switch, off: read anew at each call
    r.run_command("beasts.rings");
    CHECK(in_log(r.fake, "rings 3 shown false"));
    g_fake_rings_shown = true;
    r.run_command("beasts.open");
    CHECK(in_log(r.fake, "opened true"));
    REQUIRE(r.fake.wheels.size() == 1);
    const auto w = r.fake.wheels[0];
    CHECK(w.items == std::vector<std::string>{"Beasts", "Wolf (out)", "Dismiss", "Attack", "Bear", "Undead", "Raise", "Spirits"});
    CHECK(w.parents == std::vector<int32_t>{-1, 0, 1, 1, 0, -1, 5, 5});  // titles, their entries, a wolf's two orders
    w.cb(kClient, 3, w.user);  // Beasts / Wolf (out) / Attack
    CHECK(in_log(r.fake, "beasts picked 1 Attack [1,2]"));
    r.run_command("beasts.open");
    r.fake.wheels[1].cb(kClient, 4, r.fake.wheels[1].user);  // Beasts / Bear
    CHECK(in_log(r.fake, "beasts picked 2 Bear [2]"));
    r.run_command("beasts.open");
    r.fake.wheels[2].cb(kClient, 7, r.fake.wheels[2].user);  // Undead / Spirits
    CHECK(in_log(r.fake, "undead picked 2 Spirits [2]"));
    // a title is never picked by the wheel; if the core says so anyway, nothing runs
    r.run_command("beasts.open");
    r.fake.log.clear();
    r.fake.wheels[3].cb(kClient, 0, r.fake.wheels[3].user);
    CHECK(!in_log(r.fake, "picked"));
}

TEST_CASE("lua 1.44: with rings, one section adds no ring of its own: flat labels open as before, its sub-entries as a second ring") {
    Rig r(L"wgroup6");
    WheelRings rings;
    add_script(r.dir, "undead", std::string(kUndead2) +
                                    "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('summons', 'Summons'))) end)\n");
    {
        Host host(&r.api, r.dir);
        host.load_all();
        r.run_command("undead.open");
        REQUIRE(r.fake.wheels.size() == 1);
        CHECK(r.fake.wheels[0].items == std::vector<std::string>{"Raise", "Spirits"});
        CHECK(r.fake.wheels[0].parents.empty());  // through EmfApi::wheel_open, as on any core
        r.fake.wheels[0].cb(kClient, 0, r.fake.wheels[0].user);
        CHECK(in_log(r.fake, "undead picked 1 Raise [1]"));
    }
    Rig r2(L"wgroup7");
    add_script(r2.dir, "beasts", kBeasts2);
    Host host(&r2.api, r2.dir);
    host.load_all();
    r2.run_command("beasts.open");
    REQUIRE(r2.fake.wheels.size() == 1);
    CHECK(r2.fake.wheels[0].items == std::vector<std::string>{"Wolf (out)", "Dismiss", "Attack", "Bear"});
    CHECK(r2.fake.wheels[0].parents == std::vector<int32_t>{-1, 0, 0, -1});
    r2.fake.wheels[0].cb(kClient, 1, r2.fake.wheels[0].user);
    CHECK(in_log(r2.fake, "beasts picked 1 Dismiss [1,1]"));
}

TEST_CASE("lua 1.44: without rings, sections stay the flat list of 1.9, and a section with sub-entries is an error a pcall can catch") {
    Rig r(L"wgroup8");
    add_script(r.dir, "beasts",
               "emf.log('rings ' .. emf.wheel_rings() .. ' shown ' .. tostring(select(2, emf.wheel_rings())))\n"
               "local ok, why = pcall(emf.wheel_section, 'summons', 'Beasts', {{label = 'Wolf', 'Dismiss'}}, function() end)\n"
               "emf.log('nested ' .. tostring(ok) .. ' ' .. tostring(why))\n"
               "emf.wheel_section('summons', 'Beasts', {'Call Wolf'}, function(w, i, l, p) emf.log('beasts picked ' .. i .. ' [' .. table.concat(p, ',') .. ']') end)\n"
               "emf.command('open', '', function() emf.wheel_group('summons', 'Summons') end)\n");
    add_script(r.dir, "undead", kUndead2);
    Host host(&r.api, r.dir);
    host.load_all();
    REQUIRE(host.status("beasts") == "running");
    CHECK(in_log(r.fake, "rings 1 shown false"));
    CHECK(in_log(r.fake, "nested false"));
    CHECK(in_log(r.fake, "need Kiln 1.0"));
    r.run_command("beasts.open");
    REQUIRE(r.fake.wheels.size() == 1);
    CHECK(r.fake.wheels[0].items == std::vector<std::string>{"Beasts: Call Wolf", "Undead: Raise", "Undead: Spirits"});
    CHECK(r.fake.wheels[0].parents.empty());
    r.fake.wheels[0].cb(kClient, 0, r.fake.wheels[0].user);
    CHECK(in_log(r.fake, "beasts picked 1 [1]"));
}

TEST_CASE("lua 1.44: a section's sub-entries go one level deep (the group may add a ring); a table entry needs a label") {
    Rig r(L"wgroup9");
    WheelRings rings;
    add_script(r.dir, "beasts",
               "local ok, why = pcall(emf.wheel_section, 'summons', 'Beasts', {{label = 'Wolf', {label = 'Orders', 'Attack'}}}, function() end)\n"
               "emf.log('deep ' .. tostring(ok) .. ' ' .. tostring(why))\n"
               "ok, why = pcall(emf.wheel_section, 'summons', 'Beasts', {{'Wolf', 'Bear'}}, function() end)\n"
               "emf.log('unnamed ' .. tostring(ok) .. ' ' .. tostring(why))\n");
    Host host(&r.api, r.dir);
    host.load_all();
    REQUIRE(host.status("beasts") == "running");
    CHECK(in_log(r.fake, "deep false"));
    CHECK(in_log(r.fake, "\"Orders\" has sub-entries in ring 3: here a wheel has at most 2"));
    CHECK(in_log(r.fake, "unnamed false"));
    CHECK(in_log(r.fake, "entry 1 is a table without a label"));
}

TEST_CASE("lua 1.44: a section published again, removed or reloaded while a wheel with rings is open: the pick is the right mod's or nobody's") {
    Rig r(L"wgroup10");
    WheelRings rings;
    add_script(r.dir, "beasts", std::string(kBeasts2) +
                                    "emf.command('again', '', function() emf.wheel_section('summons', 'Beasts', {'Fox', {label = 'Wolf', 'Call'}},\n"
                                    "  function(w, i, l, p) emf.log('new beasts picked ' .. i .. ' ' .. l .. ' [' .. table.concat(p, ',') .. ']') end) end)\n"
                                    "emf.command('clear', '', function() emf.wheel_section('summons', 'Beasts', nil) end)\n");
    add_script(r.dir, "undead", kUndead2);
    Host host(&r.api, r.dir);
    host.load_all();
    r.run_command("beasts.open");
    r.run_command("beasts.again");
    REQUIRE(r.fake.wheels.size() == 1);
    r.fake.wheels[0].cb(kClient, 3, r.fake.wheels[0].user);  // what was shown: Beasts / Wolf (out) / Attack
    CHECK(in_log(r.fake, "new beasts picked 1 Attack [1,2]"));
    r.run_command("beasts.open");
    r.run_command("beasts.clear");
    r.fake.log.clear();
    r.fake.wheels[1].cb(kClient, 1, r.fake.wheels[1].user);  // Beasts / Fox: its section is gone
    CHECK(!in_log(r.fake, "picked"));
    r.run_command("beasts.again");
    r.run_command("beasts.open");
    Sleep(20);
    write(r.dir + L"\\undead\\main.lua", kUndead2);
    host.check_reload_now();
    REQUIRE(host.status("undead") == "running");
    r.fake.log.clear();
    // the first wheel's order: Undead published first, then Beasts again
    REQUIRE(r.fake.wheels.size() == 3);
    CHECK(r.fake.wheels[2].items == std::vector<std::string>{"Undead", "Raise", "Spirits", "Beasts", "Fox", "Wolf", "Call"});
    r.fake.wheels[2].cb(kClient, 1, r.fake.wheels[2].user);  // Undead / Raise, of the load before
    CHECK(!in_log(r.fake, "picked"));
}

TEST_CASE("lua 1.44: two sections of one title stay two entries; one without a title shows its mod's id; bytes that are not UTF-8 pass as they are") {
    Rig r(L"wgroup11");
    WheelRings rings;
    add_script(r.dir, "a", "emf.wheel_section('g', 'Same', {'one'}, function(w, i, l) emf.log('a picked ' .. l) end)\n"
                           "emf.command('open', '', function() emf.wheel_group('g', 'G') end)\n");
    add_script(r.dir, "b", "emf.wheel_section('g', 'Same', {'two'}, function(w, i, l) emf.log('b picked ' .. l) end)\n");
    add_script(r.dir, "c", "emf.wheel_section('g', '', {'three'}, function(w, i, l) emf.log('c picked ' .. l) end)\n");
    add_script(r.dir, "d", "emf.wheel_section('g', '\\xff', {'four'}, function(w, i, l) emf.log('d picked ' .. l) end)\n");
    Host host(&r.api, r.dir);
    host.load_all();
    r.run_command("a.open");
    REQUIRE(r.fake.wheels.size() == 1);
    CHECK(r.fake.wheels[0].items == std::vector<std::string>{"Same", "one", "Same", "two", "c", "three", "\xff", "four"});
    r.fake.wheels[0].cb(kClient, 3, r.fake.wheels[0].user);
    CHECK(in_log(r.fake, "b picked two"));
    CHECK(!in_log(r.fake, "a picked"));
}

TEST_CASE("lua 1.44: a group's limits: 64 entries in one ring, 256 with rings (titles counted)") {
    Rig r(L"wgroup12");
    WheelRings rings;
    const char* kMany =
        "emf.command('n', '<n>', function(w, args)\n"
        "  local n, t = tonumber(args[1]), {} for i = 1, n do t[i] = 'e' .. i end\n"
        "  emf.wheel_section('g', emf.id or 'T', t, function() end)\n"
        "end)\n"
        "emf.command('open', '', function() emf.log('opened ' .. tostring(emf.wheel_group('g', 'G'))) end)\n";
    add_script(r.dir, "a", kMany);
    add_script(r.dir, "b", kMany);
    Host host(&r.api, r.dir);
    host.load_all();
    const auto opens = [&] {
        r.fake.log.clear();
        r.run_command("a.open");
        return in_log(r.fake, "opened true");
    };
    CHECK(!opens());  // no section
    r.run_command("a.n 64");
    CHECK(opens());
    r.run_command("a.n 65");
    CHECK(!opens());
    r.run_command("b.n 189");  // 2 titles + 65 + 189
    CHECK(opens());
    r.run_command("b.n 190");
    CHECK(!opens());
    r.run_command("b.n 0");  // a section without entries is no section
    r.run_command("a.n 3");
    CHECK(opens());
    CHECK(r.fake.wheels.back().items == std::vector<std::string>{"e1", "e2", "e3"});
}
