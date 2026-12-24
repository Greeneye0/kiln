// SPDX-License-Identifier: MIT
// kiln.save_backup (src/save_backup.cpp as it is): the save backup at the first start of a game build Kiln has no verified
// record of, on fixture folders only (never a real save):
//   - the folders of a client (Steam accounts of every root once, the two local folders, Kiln's records) and of a server
//     (saveDirectory relative, absolute, missing), with kiln-manage's labels;
//   - the first start copies every file, byte for byte, into kiln-manage's backup format (the key set of
//     schema/fixtures/save-backup, each entry's size and SHA-256), Steam's remote/backup/, temp files and links left
//     out, and writes the build's marker; the next start of that build copies nothing;
//   - copy-only: every source file has the same bytes and modification time afterwards, and no source folder gains or
//     loses an entry, after a backup, a refusal and a failure alike;
//   - bounded: the size cap (no copy, a marker), too little free space (no copy, no marker: tried again), the newest N
//     kept (a manual backup, the markers, a folder that is not a backup and anything outside the folder never touched),
//     a partial copy of a crash cleaned up;
//   - a failure while copying and a file that changes meanwhile leave no partial copy and no marker (tried again);
//   - the backup folder inside a save folder (saveDirectory "."): never copied into itself;
//   - off (new_build_backup.enabled false): nothing;
//   - a kiln-manage restore holding the folder's .lock (Rust's File::try_lock: flock here): nothing listed or copied, no
//     marker (tried again); an app id of 0 (a non-Steam shortcut's SteamAppId) names no Steam folder;
// and (0.2.0-dev.33.23) the copies before a world is loaded without the mod content it was saved with:
//   - run_idle (a start without Kiln's mods): the worlds whose last save Kiln made with mod content in it, Kiln's records of
//     them and the characters; not a world without mod content, not one the game saved without Kiln since, not the game's
//     rolling copies; once per state of those worlds (a new-version backup that has them does not count); a record that cannot
//     be read counts as mod content, as does one of an older Kiln that did not note placed things; the second such start after the loss leaves the copy from before it alone;
//   - run_world (one loaded world, for Kiln.Content): that world only, only the save the game loaded, before and after; one
//     the game's save overtook or a full disk cut short is thrown away, with the reason;
//   - the new-version copies' "keep" never removes one of these, and these keep their own newest ten per world, besides its
//     first copy, its first for each mod's loss and its first Kiln could not judge; a loss is "done" only in a copy made for it;
//   - nothing in the save folders changes.
//   native/core/tests/test-save-backup.sh
#include <algorithm>
#include <csignal>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include <vector>

#ifndef _WIN32
#include <fcntl.h>
#include <sys/file.h>
#include <sys/resource.h>
#include <unistd.h>
#endif

#include "../src/save_backup.h"
#include "../src/services/boot_gamedata.h"
#include "nlohmann/json.hpp"

namespace fs = std::filesystem;
using nlohmann::json;
using namespace kiln::save_backup;

static int failures = 0, checks = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        ++checks;                                                                \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++failures;                                                          \
        }                                                                        \
    } while (0)
#define CHECK_MSG(cond, msg)                                                                                   \
    do {                                                                                                       \
        ++checks;                                                                                              \
        if (!(cond)) {                                                                                         \
            std::fprintf(stderr, "FAIL %s:%d: %s (%s)\n", __FILE__, __LINE__, #cond, std::string(msg).c_str()); \
            ++failures;                                                                                        \
        }                                                                                                      \
    } while (0)

// ---- scaffolding ----
static fs::path g_scratch;
static fs::path g_fixture;

static std::string read(const fs::path& p) {
    std::ifstream in(p, std::ios::binary);
    return std::string(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
}
static void put(const fs::path& p, const std::string& text) {
    fs::create_directories(p.parent_path());
    std::ofstream(p, std::ios::binary) << text;
}
static std::string sha(const std::string& text) { return kiln::boot_gd::hex_of(kiln::boot_gd::sha256(text)); }
static fs::path fresh(const std::string& name) {
    const fs::path d = g_scratch / name;
    fs::remove_all(d);
    fs::create_directories(d / "kiln");
    return d;
}

// Every entry under `dir` (links as links): relative path -> "dir", "link", or the file's bytes and modification time.
using Snapshot = std::map<std::string, std::string>;
static Snapshot snapshot(const fs::path& dir) {
    Snapshot s;
    std::error_code ec;
    if (!fs::exists(fs::symlink_status(dir, ec))) return s;
    for (fs::recursive_directory_iterator it(dir, fs::directory_options::none, ec), end; it != end; it.increment(ec)) {
        const std::string rel = it->path().lexically_relative(dir).generic_string();
        const auto st = fs::symlink_status(it->path(), ec);
        if (fs::is_symlink(st)) s[rel] = "link";
        else if (fs::is_directory(st)) s[rel] = "dir";
        else {
            const auto t = fs::last_write_time(it->path(), ec).time_since_epoch().count();
            s[rel] = read(it->path()) + "@" + std::to_string(t);
        }
    }
    return s;
}

struct Log {
    std::vector<std::pair<Level, std::string>> lines;
    bool has(const std::string& s) const {
        for (const auto& l : lines)
            if (l.second.find(s) != std::string::npos) return true;
        return false;
    }
    std::string all() const {
        std::string out;
        for (const auto& l : lines) out += l.second + "\n";
        return out;
    }
};

static const std::string kSha1 = std::string(60, 'a') + "0001";
static const std::string kSha2 = std::string(60, 'b') + "0002";
static const std::string kSha3 = std::string(60, 'c') + "0003";
static const std::string kSha4 = std::string(60, 'd') + "0004";

static Env env_for(const fs::path& game, const std::vector<Folder>& folders, const std::string& exe, Log* log, const char* side = "client") {
    Env e;
    e.root = game / "kiln" / "backups" / "new-build";
    e.side = side;
    e.exe_sha256 = exe;
    e.kiln = "0.2.0-test";
    e.folders = folders;
    if (log) e.log = [log](Level l, const std::string& s) { log->lines.emplace_back(l, s); };
    return e;
}

static std::time_t g_now = 1796385600;  // 2026-12-04T12:00:00Z
static std::time_t fake_now() { return g_now; }
static uint64_t g_fake_free = uint64_t{1} << 50;
static uint64_t fake_free(const fs::path&) { return g_fake_free; }
static int g_fail_at = -1;     // the copy hook throws at this file (0-based), -1 never
static int g_change_at = -1;   // ... appends to the file it is about to copy
static int g_copied = 0;
static std::function<void(const fs::path&)> g_on_copy;
static void copy_hook(const fs::path& src) {
    const int n = g_copied++;
    if (g_on_copy) g_on_copy(src);
    if (n == g_fail_at) throw std::runtime_error("injected read failure");
    if (n == g_change_at) std::ofstream(src, std::ios::binary | std::ios::app) << "more";
}
static void reset_hooks() {
    g_fail_at = g_change_at = -1;
    g_copied = 0;
    g_on_copy = nullptr;
    g_fake_free = uint64_t{1} << 50;
}

static std::vector<std::string> labels(const std::vector<Folder>& fs_) {
    std::vector<std::string> out;
    for (const auto& f : fs_) out.push_back(f.label);
    return out;
}
static const Folder* find(const std::vector<Folder>& fs_, const std::string& label) {
    for (const auto& f : fs_)
        if (f.label == label) return &f;
    return nullptr;
}
static std::vector<fs::path> backups_in(const fs::path& root) {
    std::vector<fs::path> out;
    std::error_code ec;
    for (const auto& e : fs::directory_iterator(root, ec))
        if (fs::is_regular_file(e.path() / "backup.json")) out.push_back(e.path());
    std::sort(out.begin(), out.end());
    return out;
}
// No half copy: only finished backups, the markers and the lock.
static void nothing_left(const fs::path& root) {
    std::error_code ec;
    for (const auto& d : fs::directory_iterator(root, ec))
        CHECK_MSG(d.path().filename() == "builds" || d.path().filename() == ".lock" || fs::is_regular_file(d.path() / "backup.json"), d.path().string());
}
static std::set<std::string> keys(const json& j) {
    std::set<std::string> out;
    for (const auto& [k, v] : j.items()) out.insert(k);
    return out;
}

// A client's game folder with two Steam roots (the same account in both: the first root's counts), the local folders and
// Kiln's records, plus things a backup leaves out.
struct Client {
    fs::path game, steam1, steam2, saved;
    std::vector<Folder> folders;
};
static Client client_fixture(const std::string& name) {
    Client c;
    c.game = fresh(name);
    const fs::path base = g_scratch / (name + "-outside");
    fs::remove_all(base);
    c.steam1 = base / "steam1";
    c.steam2 = base / "steam2";
    c.saved = base / "Saved Games";
    put(c.steam1 / "userdata" / "111" / "1203620" / "remote" / "world0.ksd", "world zero of 111");
    put(c.steam1 / "userdata" / "111" / "1203620" / "remote" / "character0.ksd", "char of 111");
    put(c.steam1 / "userdata" / "111" / "1203620" / "remote" / "backup" / "world0.ksd-1", "the game's own rolling copy");
    put(c.steam1 / "userdata" / "111" / "1203620" / "remote" / ".world0.ksd.kiln-tmp", "a half-written copy");
    put(c.steam1 / "userdata" / "111" / "999" / "remote" / "other.sav", "another game's save");
    put(c.steam1 / "userdata" / "notanid" / "1203620" / "remote" / "x.ksd", "not an account");
    put(c.steam2 / "userdata" / "111" / "1203620" / "remote" / "world0.ksd", "the same account in a second root");
    put(c.steam2 / "userdata" / "222" / "1203620" / "remote" / "world1.ksd", "world one of 222");
    put(c.saved / "keen games" / "Enshrouded" / "default" / "world2.ksd", "a local world");
    put(c.saved / "keen games" / "Enshrouded" / "settings.json", "{}");
    put(c.game / "kiln" / "data" / "characters" / "c1.json", "character sidecar");
    put(c.game / "kiln" / "data" / "characters" / "items" / "c1.json", "its item values");
    put(c.game / "kiln" / "data" / "worlds" / "0a1b2c3d" / "manifests" / "7.json", "gen 7");
    put(c.game / "kiln" / "data" / "worlds" / "0a1b2c3d" / "blobs" / "ab" / "abcd", "blob");
    put(c.game / "kiln" / "data" / "worldtables" / "worlds" / "0a1b2c3d.json", "materials");
    put(c.game / "kiln" / "data" / "kiln.terrain" / "w" / "witness.bin", "witness");
    put(c.game / "kiln" / "data" / "other" / "not-a-world-record.json", "left out");
#ifndef _WIN32
    put(base / "elsewhere.ksd", "outside, reached through a link");
    fs::create_symlink(base / "elsewhere.ksd", c.steam1 / "userdata" / "111" / "1203620" / "remote" / "linked.ksd");
    fs::create_directory_symlink(base, c.game / "kiln" / "data" / "worlds" / "linked-dir");
#endif
    c.folders = client_folders(c.game, {c.steam1, c.steam2}, "1203620", c.saved);
    return c;
}
static Snapshot client_sources(const Client& c) {
    Snapshot s;
    for (const auto& [k, v] : snapshot(c.steam1)) s["steam1/" + k] = v;
    for (const auto& [k, v] : snapshot(c.steam2)) s["steam2/" + k] = v;
    for (const auto& [k, v] : snapshot(c.saved)) s["saved/" + k] = v;
    for (const auto& [k, v] : snapshot(c.game / "kiln" / "data")) s["data/" + k] = v;
    return s;
}

// ---- tests ----
static void test_rel_and_time() {
    CHECK(rel_ok("world0.ksd"));
    CHECK(rel_ok("default/world2.ksd"));
    CHECK(!rel_ok(""));
    CHECK(!rel_ok("/abs"));
    CHECK(!rel_ok("a//b"));
    CHECK(!rel_ok("a/./b"));
    CHECK(!rel_ok("../up"));
    CHECK(!rel_ok("a\\b"));
    CHECK(!rel_ok("c:x"));
    CHECK(!rel_ok("dot."));
    CHECK(!rel_ok("space /x"));
    CHECK(!rel_ok(std::string("nul\0x", 5)));
    CHECK(stamp(1796385600) == "20261204T120000Z");
    CHECK(rfc3339(1796385600) == "2026-12-04T12:00:00Z");
    CHECK(rfc3339(0) == "1970-01-01T00:00:00Z");
}

static void test_folders() {
    const Client c = client_fixture("folders");
    const auto l = labels(c.folders);
    const std::vector<std::string> want{"steam-111", "steam-222", "local", "kiln-characters", "kiln-worlds", "kiln-worldtables", "kiln-terrain"};
    CHECK_MSG(l == want, [&] { std::string s; for (auto& x : l) s += x + " "; return s; }());
    CHECK(find(c.folders, "steam-111")->path == (c.steam1 / "userdata" / "111" / "1203620" / "remote").lexically_normal());
    CHECK(!find(c.folders, "steam-111")->recursive);
    CHECK(find(c.folders, "local")->recursive);
    CHECK(find(c.folders, "local")->path == (c.saved / "keen games" / "Enshrouded").lexically_normal());
    CHECK(find(c.folders, "kiln-characters")->recursive);
    CHECK(find(c.folders, "kiln-worlds")->recursive);
    CHECK(!find(c.folders, "kiln-worldtables")->recursive);
    CHECK(find(c.folders, "kiln-terrain")->recursive);
    // the second local folder when it is there; no app id: no Steam folder; no saved games: no local folder
    put(c.saved / "Enshrouded" / "x.ksd", "second local");
    const auto more = labels(client_folders(c.game, {c.steam1}, "1203620", c.saved));
    CHECK((more == std::vector<std::string>{"steam-111", "local", "local2", "kiln-characters", "kiln-worlds", "kiln-worldtables", "kiln-terrain"}));
    const auto none = labels(client_folders(c.game, {c.steam1}, "", {}));
    CHECK((none == std::vector<std::string>{"kiln-characters", "kiln-worlds", "kiln-worldtables", "kiln-terrain"}));
    CHECK(labels(client_folders(c.game, {c.steam1}, "../1203620", {})) == none);  // an app id is digits only
    put(c.steam1 / "userdata" / "111" / "0" / "remote" / "shortcut.sav", "not the game's");
    CHECK(labels(client_folders(c.game, {c.steam1}, "0", {})) == none);  // 0: a non-Steam shortcut's, no app
    CHECK(labels(client_folders(c.game, {c.steam1}, "000", {})) == none);
    fs::remove_all(c.steam1 / "userdata" / "111" / "0");

    // a server: default savegame, a relative and an absolute saveDirectory; all five folders listed (a restore puts back
    // one deleted since), the Kiln ones only copied when there
    const fs::path s = fresh("server-folders");
    auto f = server_folders(s);
    CHECK((labels(f) == std::vector<std::string>{"savegame", "kiln-worlds", "kiln-worldtables", "kiln-build-regions", "kiln-terrain"}));
    CHECK(f[0].path == (s / "savegame").lexically_normal() && f[0].recursive);
    CHECK(f[3].path == (s / "kiln" / "data" / "kiln.build" / "regions").lexically_normal() && !f[3].recursive);
    put(s / "enshrouded_server.json", R"({"saveDirectory": "./saves/main"})");
    CHECK(server_folders(s)[0].path == (s / "saves" / "main").lexically_normal());
    const fs::path abs = g_scratch / "abs-saves";
    put(s / "enshrouded_server.json", json{{"saveDirectory", abs.string()}}.dump());
    CHECK(server_folders(s)[0].path == abs.lexically_normal());
    put(s / "enshrouded_server.json", "{ not json");
    CHECK(server_folders(s)[0].path == (s / "savegame").lexically_normal());
}

static void test_first_start_copies_once() {
    reset_hooks();
    const Client c = client_fixture("first");
    const Snapshot before = client_sources(c);
    Log log;
    Env e = env_for(c.game, c.folders, kSha1, &log);
    const Result r = run(e);
    CHECK_MSG(r.outcome == Outcome::Made, log.all() + r.why);
    const auto made = backups_in(e.root);
    CHECK(made.size() == 1);
    if (made.size() != 1) return;
    CHECK(r.folder == made[0]);
    CHECK(made[0].filename() == "20261204T120000Z-aaaaaaaaaaaa");
    CHECK_MSG(client_sources(c) == before, "a source changed");

    // the manifest: kiln-manage's format, the fixture's keys
    const json m = json::parse(read(made[0] / "backup.json"));
    const json fx = json::parse(read(g_fixture / "client" / "20261204T120000Z-1a2b3c4d5e6f" / "backup.json"));
    CHECK_MSG(keys(m) == keys(fx), m.dump());
    CHECK(m["format"] == 1 && m["gameId"] == "client" && m["id"] == "20261204T120000Z-aaaaaaaaaaaa");
    CHECK(m["created"] == "2026-12-04T12:00:00Z" && m["reason"] == "launch" && m["newBuild"] == kSha1);
    CHECK(m["profileId"].is_null() && m["fingerprint"].is_null() && m["note"].is_null());
    std::map<std::string, std::string> want{
        {"steam-111/world0.ksd", "world zero of 111"},
        {"steam-111/character0.ksd", "char of 111"},
        {"steam-222/world1.ksd", "world one of 222"},
        {"local/default/world2.ksd", "a local world"},
        {"local/settings.json", "{}"},
        {"kiln-characters/c1.json", "character sidecar"},
        {"kiln-characters/items/c1.json", "its item values"},
        {"kiln-worlds/0a1b2c3d/manifests/7.json", "gen 7"},
        {"kiln-worlds/0a1b2c3d/blobs/ab/abcd", "blob"},
        {"kiln-worldtables/0a1b2c3d.json", "materials"},
        {"kiln-terrain/w/witness.bin", "witness"},
    };
    uint64_t bytes = 0;
    std::map<std::string, std::string> got;
    for (const auto& en : m["entries"]) {
        CHECK_MSG(keys(en) == keys(fx["entries"][0]), en.dump());
        const std::string key = en["dir"].get<std::string>() + "/" + en["rel"].get<std::string>();
        const std::string text = read(made[0] / en["dir"].get<std::string>() / en["rel"].get<std::string>());
        got[key] = text;
        CHECK_MSG(en["size"] == text.size() && en["sha256"] == sha(text), key);
        CHECK_MSG(rel_ok(en["rel"].get<std::string>()), key);
        bytes += text.size();
    }
    CHECK_MSG(got == want, m["entries"].dump());
    CHECK(m["files"] == want.size() && m["bytes"] == bytes);
    CHECK(r.files == want.size() && r.bytes == bytes);
    // entries sorted by folder order, then path (a stable manifest)
    CHECK(m["entries"][0]["dir"] == "steam-111");
    // the marker
    const json mk = json::parse(read(e.root / "builds" / (kSha1 + ".json")));
    CHECK(mk["format"] == 1 && mk["build"] == kSha1 && mk["side"] == "client" && mk["outcome"] == "made");
    CHECK(mk["backup"] == "20261204T120000Z-aaaaaaaaaaaa" && mk["kiln"] == "0.2.0-test");
    CHECK(log.has("20261204T120000Z-aaaaaaaaaaaa") && log.has("11 files"));
    CHECK(!fs::exists(made[0] / "steam-111" / "backup"));

    // the next start of this build: nothing copied, the backup named
    g_now += 60;
    Log again;
    e.log = [&again](Level l, const std::string& s) { again.lines.emplace_back(l, s); };
    const Result r2 = run(e);
    CHECK(r2.outcome == Outcome::Done);
    CHECK(r2.folder == made[0]);
    CHECK(backups_in(e.root).size() == 1);
    CHECK(client_sources(c) == before);
}

static void test_keep_newest() {
    reset_hooks();
    const Client c = client_fixture("keep");
    Env e = env_for(c.game, c.folders, kSha1, nullptr);
    e.options.keep = 2;
    // things in the folder that are not its automatic backups, and one outside it
    put(e.root / "20200101T000000Z" / "backup.json", json{{"format", 1}, {"id", "20200101T000000Z"}, {"created", "2020-01-01T00:00:00Z"},
                                                          {"reason", "manual"}, {"entries", json::array()}}.dump());
    put(e.root / "notes" / "readme.txt", "the player's own folder");
    put(e.root / ".20200101T000000Z-x.partial" / "steam-111" / "world0.ksd", "a crash's partial copy");
    put(c.game / "kiln" / "backups" / "20261101-120000-before" / "backup.json", R"({"format":1,"name":"before"})");  // Kiln.Saves'
    const Snapshot outside = snapshot(c.game / "kiln" / "backups" / "20261101-120000-before");
    const Snapshot before = client_sources(c);
    std::vector<std::string> ids;
    for (const std::string& exe : {kSha1, kSha2, kSha3}) {
        g_now += 3600;
        e.exe_sha256 = exe;
        const Result r = run(e);
        CHECK(r.outcome == Outcome::Made);
        ids.push_back(r.folder.filename().string());
    }
    const auto left = backups_in(e.root);
    std::set<std::string> names;
    for (const auto& p : left) names.insert(p.filename().string());
    CHECK_MSG((names == std::set<std::string>{"20200101T000000Z", ids[1], ids[2]}), [&] { std::string s; for (auto& x : names) s += x + " "; return s; }());
    CHECK(fs::exists(e.root / "notes" / "readme.txt"));
    CHECK(!fs::exists(e.root / ".20200101T000000Z-x.partial"));
    for (const std::string& exe : {kSha1, kSha2, kSha3}) CHECK(fs::exists(e.root / "builds" / (exe + ".json")));
    CHECK(snapshot(c.game / "kiln" / "backups" / "20261101-120000-before") == outside);
    CHECK(client_sources(c) == before);
    // the oldest's build stays backed up once: its marker is kept, so its next start copies nothing
    e.exe_sha256 = kSha1;
    CHECK(run(e).outcome == Outcome::Done);
}

static void test_too_big_and_no_room() {
    reset_hooks();
    const Client c = client_fixture("bounds");
    const Snapshot before = client_sources(c);
    Log log;
    Env e = env_for(c.game, c.folders, kSha1, &log);
    e.options.max_bytes = 20;
    Result r = run(e);
    CHECK(r.outcome == Outcome::TooBig);
    CHECK(backups_in(e.root).empty());
    CHECK(r.bytes > 20 && r.files == 11);
    CHECK(log.has("max_mib"));
    CHECK(json::parse(read(e.root / "builds" / (kSha1 + ".json")))["outcome"] == "too-big");
    CHECK(run(e).outcome == Outcome::Done);  // said once; deleting the marker tries again

    e.exe_sha256 = kSha2;
    e.options.max_bytes = uint64_t{1} << 40;
    g_fake_free = 100;  // the copy plus 2 GiB must stay free
    r = run(e);
    CHECK(r.outcome == Outcome::NoRoom);
    CHECK(backups_in(e.root).empty());
    CHECK(!fs::exists(e.root / "builds" / (kSha2 + ".json")));
    CHECK(log.has("free"));
    g_fake_free = uint64_t{1} << 50;
    g_now += 10;
    CHECK(run(e).outcome == Outcome::Made);  // the next start tries again
    CHECK(client_sources(c) == before);
}

static void test_nothing_and_off() {
    reset_hooks();
    const fs::path game = fresh("empty");
    Env e = env_for(game, client_folders(game, {}, "1203620", {}), kSha1, nullptr);
    CHECK(run(e).outcome == Outcome::Nothing);
    CHECK(backups_in(e.root).empty());
    CHECK(json::parse(read(e.root / "builds" / (kSha1 + ".json")))["outcome"] == "nothing");
    CHECK(run(e).outcome == Outcome::Done);

    const Client c = client_fixture("off");
    Env off = env_for(c.game, c.folders, kSha1, nullptr);
    off.options.enabled = false;
    CHECK(run(off).outcome == Outcome::Off);
    CHECK(!fs::exists(off.root));
    // a bad exe hash names no marker: refused, nothing written
    Env bad = env_for(c.game, c.folders, "../../x", nullptr);
    CHECK(run(bad).outcome == Outcome::Failed);
    CHECK(!fs::exists(bad.root));
}

static void test_failures_leave_nothing() {
    const Client c = client_fixture("fail");
    const Snapshot before = client_sources(c);
    Log log;
    Env e = env_for(c.game, c.folders, kSha1, &log);
    reset_hooks();
    g_fail_at = 3;
    Result r = run(e);
    CHECK(r.outcome == Outcome::Failed);
    CHECK_MSG(r.why.find("injected read failure") != std::string::npos, r.why);
    CHECK(backups_in(e.root).empty());
    CHECK(!fs::exists(e.root / "builds" / (kSha1 + ".json")));
    {
        std::error_code ec;
        for (const auto& d : fs::directory_iterator(e.root, ec))
            CHECK_MSG(d.path().filename() == "builds" || d.path().filename() == ".lock", d.path().string());
    }
    CHECK(client_sources(c) == before);

    // a file that changes while it is copied: its size is not the one listed
    reset_hooks();
    g_change_at = 0;
    g_now += 10;
    r = run(e);
    CHECK(r.outcome == Outcome::Failed);
    CHECK_MSG(r.why.find("changed while") != std::string::npos, r.why);
    CHECK(backups_in(e.root).empty());
    CHECK(!fs::exists(e.root / "builds" / (kSha1 + ".json")));

    // a source path kiln-manage's restore would refuse: refused here too, before any copy
    reset_hooks();
    g_now += 10;
    std::vector<Folder> f = c.folders;
    const fs::path odd = g_scratch / "odd-names";
    put(odd / "trailing." , "x");
    f.push_back({"odd", odd, true});
    Env e2 = env_for(c.game, f, kSha1, nullptr);
    r = run(e2);
#ifndef _WIN32
    CHECK(r.outcome == Outcome::Failed);
    CHECK(backups_in(e.root).empty());
#endif
    // then a clean start makes it
    reset_hooks();
    g_now += 10;
    CHECK(run(e).outcome == Outcome::Made);
}

static void test_backup_folder_inside_a_save_folder() {
    reset_hooks();
    const fs::path game = fresh("inside");
    put(game / "enshrouded_server.json", R"({"saveDirectory": "."})");
    put(game / "3ad85aea", "the world");
    Env e = env_for(game, server_folders(game), kSha1, nullptr, "server");
    put(e.root / "old" / "backup.json", "{}");  // already in the backup folder: never copied
    Result r = run(e);
    CHECK(r.outcome == Outcome::Made);
    const json m = json::parse(read(r.folder / "backup.json"));
    bool saw_world = false;
    for (const auto& en : m["entries"]) {
        const std::string rel = en["rel"].get<std::string>();
        CHECK_MSG(rel.rfind("kiln/backups", 0) != 0, rel);
        saw_world = saw_world || (en["dir"] == "savegame" && rel == "3ad85aea");
    }
    CHECK(saw_world);
    CHECK(m["gameId"] == "server");
    // a second build later: the first backup is not copied into the second
    g_now += 10;
    e.exe_sha256 = kSha2;
    r = run(e);
    CHECK(r.outcome == Outcome::Made);
    const json m2 = json::parse(read(r.folder / "backup.json"));
    for (const auto& en : m2["entries"]) CHECK(en["rel"].get<std::string>().rfind("kiln/backups", 0) != 0);
}

// A launcher restore of these saves (kiln-manage holds <root>/.lock with Rust's File::try_lock, flock on Linux): a start
// meanwhile copies nothing and marks nothing; the next one makes the backup.
static void test_restore_lock() {
#ifndef _WIN32
    reset_hooks();
    const Client c = client_fixture("lock");
    const Snapshot before = client_sources(c);
    Log log;
    Env e = env_for(c.game, c.folders, kSha1, &log);
    fs::create_directories(e.root);
    const int held = ::open((e.root / ".lock").c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0644);
    CHECK(held >= 0 && ::flock(held, LOCK_EX | LOCK_NB) == 0);
    Result r = run(e);
    CHECK_MSG(r.outcome == Outcome::Failed, log.all());
    CHECK_MSG(r.why.find("restoring") != std::string::npos, r.why);
    CHECK(g_copied == 0);
    CHECK(backups_in(e.root).empty());
    CHECK(!fs::exists(e.root / "builds" / (kSha1 + ".json")));
    CHECK(client_sources(c) == before);
    ::close(held);
    g_now += 10;
    r = run(e);
    CHECK(r.outcome == Outcome::Made);
    // the lock is let go once the backup is made: a restore can take it again
    const int again = ::open((e.root / ".lock").c_str(), O_RDWR | O_CLOEXEC);
    CHECK(again >= 0 && ::flock(again, LOCK_EX | LOCK_NB) == 0);
    if (again >= 0) ::close(again);
#endif
}

// ---- before a world is loaded without the mod content it was saved with ----
static const char* const kWorldA = "0a1b2c3d-0000-4000-8000-00000000000a";
static const char* const kWorldB = "0a1b2c3d-0000-4000-8000-00000000000b";
static const char* const kWorldC = "0a1b2c3d-0000-4000-8000-00000000000c";

static std::string le32(uint32_t v) { return {static_cast<char>(v), static_cast<char>(v >> 8), static_cast<char>(v >> 16), static_cast<char>(v >> 24)}; }
// A world file as the game writes it: "SV2C", the GUID at 0x0c in Windows byte order, revision, UTC seconds, the rest.
static std::string world_bytes(const std::string& guid, uint32_t rev, uint32_t unix_s, const std::string& rest) {
    std::string hex;
    for (const char c : guid)
        if (c != '-') hex += c;
    std::string raw;
    for (size_t i = 0; i < 32; i += 2) raw += static_cast<char>(std::stoi(hex.substr(i, 2), nullptr, 16));
    std::string g{raw[3], raw[2], raw[1], raw[0], raw[5], raw[4], raw[7], raw[6]};
    g += raw.substr(8);
    return "SV2C" + std::string(8, '\x01') + g + le32(rev) + le32(unix_s) + rest;
}
// Kiln.Saves' record of one save: a manifest under the revision and time, and one blob per bundle.
static void record(const fs::path& worlds, const std::string& guid, uint32_t rev, uint32_t unix_s, const json& content, const json& gamedata,
                   bool pending = false) {
    json bundles = json::object();
    const auto bundle = [&](const char* scope, const char* key, const json& value) {
        if (value.is_null()) return;
        const std::string text = json{{"format", 1}, {"scope", scope}, {"keys", {{key, value}}}}.dump();
        put(worlds / guid / "blobs" / sha(text).substr(0, 2) / (sha(text) + ".json"), text);
        bundles[scope] = {{"sha256", sha(text)}, {"size", text.size()}};
    };
    bundle("world/kiln.content", "missing-content", content);
    bundle("world/kiln.gamedata", "missing-gamedata", gamedata);
    char name[48];
    if (pending) std::snprintf(name, sizeof name, "%010u.pending.json", rev);
    else std::snprintf(name, sizeof name, "%010u-%u.json", rev, unix_s);
    put(worlds / guid / "manifests" / name, json{{"format", 1}, {"world", guid}, {"revision", rev}, {"bundles", bundles}}.dump());
}
static const json kItems{{"Format", 1}, {"Items", {{"5f0c9e2a-0000-4000-8000-000000000001", {{"Name", "hidden_drawer"}}}}}};
static const json kNoItems{{"Format", 1}, {"Items", json::object()}};
// a save by 0.2.0-dev.33.23 or later: what mods placed was noted, and there was nothing
static const json kNonePlaced{{"Format", 1}, {"Clones", json::object()}, {"Placed", json::object()}, {"PlacedAt", 7}};
static const json kPlaced{{"Format", 1}, {"Clones", json::object()}, {"Placed", {{"5f0c9e2a-0000-4000-8000-000000000002", {{"Name", "drawer"}}}}}};

// A client with three worlds: A (Steam) saved with mod content, B (Steam) saved by Kiln without any, C (local) with mod
// content on its record's revision 5 but saved by the game without Kiln since (revision 6).
struct Modded {
    Client c;
    fs::path remote, data;
    Env env;
};
static Modded modded_fixture(const std::string& name, Log* log) {
    Modded m{client_fixture(name), {}, {}, {}};
    m.remote = m.c.steam1 / "userdata" / "111" / "1203620" / "remote";
    m.data = m.c.game / "kiln" / "data";
    put(m.remote / "world0.ksd", world_bytes(kWorldA, 40, 1000, "chests of A"));
    put(m.remote / "world1.ksd", world_bytes(kWorldB, 7, 2000, "B"));
    put(m.c.saved / "keen games" / "Enshrouded" / "default" / "world2.ksd", world_bytes(kWorldC, 6, 3000, "C, already without its blocks"));
    put(m.c.saved / "keen games" / "Enshrouded" / "default" / "backup" / "world2.ksd.backup-1", world_bytes(kWorldC, 4, 2500, "rolling"));
    record(m.data / "worlds", kWorldA, 40, 1000, kItems, nullptr);
    record(m.data / "worlds", kWorldB, 7, 2000, kNoItems, kNonePlaced);
    record(m.data / "worlds", kWorldC, 5, 2900, kItems, kPlaced);
    put(m.data / "worldtables" / "worlds" / (std::string(kWorldA) + ".json"), "materials of A");
    put(m.data / "worldtables" / "worlds" / (std::string(kWorldC) + ".json"), "materials of C");
    put(m.data / "kiln.terrain" / kWorldB / "mod.json", "terrain of B");
    put(m.data / "kiln.terrain" / kWorldA / "mod.json", "terrain of A");
    m.c.folders = client_folders(m.c.game, {m.c.steam1, m.c.steam2}, "1203620", m.c.saved);
    m.env = env_for(m.c.game, m.c.folders, kSha1, log);
    return m;
}
static std::set<std::string> copied(const fs::path& backup) {
    std::set<std::string> out;
    const json m = json::parse(read(backup / "backup.json"));
    for (const auto& e : m["entries"]) {
        const std::string key = e["dir"].get<std::string>() + "/" + e["rel"].get<std::string>();
        const std::string text = read(backup / e["dir"].get<std::string>() / e["rel"].get<std::string>());
        CHECK_MSG(e["size"] == text.size() && e["sha256"] == sha(text), key);
        out.insert(key);
    }
    return out;
}
static std::string join(const std::set<std::string>& s) {
    std::string out;
    for (const auto& x : s) out += x + " ";
    return out;
}

static void test_idle_start_copies_modded_worlds() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("idle", &log);
    const Snapshot before = client_sources(m.c);
    const Result r = run_idle(m.env, "unverified", "the player declined to continue with mods");
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome != Outcome::Made) return;
    const json j = json::parse(read(r.folder / "backup.json"));
    CHECK(j["format"] == 1 && j["reason"] == "launch" && j["gameId"] == "client" && j["id"] == r.folder.filename().string());
    CHECK(j["withoutMods"] == "unverified" && !j.contains("newBuild") && j["note"].is_string());
    CHECK_MSG(j["missingContent"]["worlds"] == json::array({{{"world", kWorldA}, {"revision", 40}, {"worldUnix", 1000}, {"dir", "steam-111"}, {"rel", "world0.ksd"}}}),
              j["missingContent"].dump());
    std::set<std::string> got = copied(r.folder), records;
    for (auto it = got.begin(); it != got.end();) {
        if (it->rfind("kiln-worlds/", 0) == 0) records.insert(*it), it = got.erase(it);
        else ++it;
    }
    // A with Kiln's records of it, the characters beside it; not B, not C, no rolling copy, no other world's records
    const std::set<std::string> want{"steam-111/world0.ksd", "steam-111/character0.ksd", "local/settings.json", "kiln-characters/c1.json", "kiln-characters/items/c1.json",
                                     "kiln-worldtables/" + std::string(kWorldA) + ".json", "kiln-terrain/" + std::string(kWorldA) + "/mod.json",
                                     "kiln-terrain/w/witness.bin", "kiln-worldtables/0a1b2c3d.json"};  // the last two: no world's id, so kept
    CHECK_MSG(got == want, join(got));
    CHECK_MSG(records.count("kiln-worlds/" + std::string(kWorldA) + "/manifests/0000000040-1000.json") == 1, join(records));
    for (const std::string& rec : records) CHECK_MSG(rec.find(kWorldB) == std::string::npos && rec.find(kWorldC) == std::string::npos, rec);
    CHECK(read(r.folder / "steam-111" / "world0.ksd") == world_bytes(kWorldA, 40, 1000, "chests of A"));
    CHECK(client_sources(m.c) == before);
    CHECK(!fs::exists(m.env.root / "builds"));  // no marker: the copy itself says what is copied
    CHECK_MSG(log.has("world0.ksd") && log.has(r.folder.filename().string()), log.all());

    // the same start again (the game was closed without a save): nothing new
    g_now += 60;
    Result again = run_idle(m.env, "unverified", "again");
    CHECK(again.outcome == Outcome::Done && again.folder == r.folder);
    CHECK(backups_in(m.env.root).size() == 1);
    // the game loaded A without the mods and saved it: its things are gone from the file, and the copy from before stays
    put(m.remote / "world0.ksd", world_bytes(kWorldA, 41, 1100, "A without its chests"));
    g_now += 60;
    again = run_idle(m.env, "unverified", "again");
    CHECK(again.outcome == Outcome::Nothing);
    CHECK(backups_in(m.env.root).size() == 1 && read(r.folder / "steam-111" / "world0.ksd") == world_bytes(kWorldA, 40, 1000, "chests of A"));
    // played on with the mods: the next start without them copies the newer state
    put(m.remote / "world0.ksd", world_bytes(kWorldA, 50, 1200, "chests of A, more of them"));
    record(m.data / "worlds", kWorldA, 50, 1200, nullptr, kPlaced, /*pending=*/true);
    g_now += 60;
    again = run_idle(m.env, "no-mods", "again");
    CHECK_MSG(again.outcome == Outcome::Made && again.folder != r.folder, log.all());
    CHECK(backups_in(m.env.root).size() == 2);
}

static void test_idle_start_edges() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("idle-edges", &log);
    // nothing at risk: no folder is even made
    record(m.data / "worlds", kWorldA, 40, 1000, kNoItems, kNonePlaced);
    CHECK_MSG(run_idle(m.env, "safe-idle", "x").outcome == Outcome::Nothing, log.all());
    CHECK(!fs::exists(m.env.root));
    // a record that cannot be read may hold anything: copied
    put(m.data / "worlds" / kWorldA / "manifests" / "0000000040-1000.json", "{ broken");
    Result r = run_idle(m.env, "safe-idle", "x");
    CHECK_MSG(r.outcome == Outcome::Made && log.has("cannot be read"), log.all());
    // saved by a Kiln before 0.2.0-dev.33.23: no item or clone of a mod, and what was placed was not noted. Copied, once
    const json older{{"Format", 1}, {"Clones", json::object()}};
    for (const json& gamedata : {json(nullptr), older}) {
        Modded o = modded_fixture("idle-older", &log);
        record(o.data / "worlds", kWorldA, 40, 1000, kNoItems, gamedata);
        log.lines.clear();
        r = run_idle(o.env, "safe-idle", "x");
        CHECK_MSG(r.outcome == Outcome::Made && log.has("older Kiln") && log.has("may have been"), log.all());
        g_now += 5;
        CHECK(run_idle(o.env, "safe-idle", "x").outcome == Outcome::Done && backups_in(o.env.root).size() == 1);
        WorldCopy blind;
        blind.file = o.remote / "world0.ksd";
        CHECK(run_world(o.env, blind).outcome == Outcome::Done);
    }
    // a blob that is gone counts the same
    Modded g = modded_fixture("idle-blob-gone", &log);
    fs::remove_all(g.data / "worlds" / kWorldA / "blobs");
    CHECK(run_idle(g.env, "safe-idle", "x").outcome == Outcome::Made);

    // a new-version copy of this very start has the world already (the first start of an unknown version, answered with No):
    // it goes with the newest `keep` of its kind, so the start without mods has its own copy (test_a_loss_has_a_copy_of_its_own)
    Modded n = modded_fixture("idle-new-build", &log);
    const Result first = run(n.env);
    CHECK(first.outcome == Outcome::Made);
    r = run_idle(n.env, "unverified", "x");
    CHECK(r.outcome == Outcome::Made && r.folder != first.folder);
    CHECK(backups_in(n.env.root).size() == 2);

    // off, too big, no room, a restore running, a failure: nothing is left, the player is told, the next start tries again
    Modded b = modded_fixture("idle-bounds", &log);
    const Snapshot before = client_sources(b.c);
    b.env.options.enabled = false;
    CHECK(run_idle(b.env, "safe-idle", "x").outcome == Outcome::Off);
    b.env.options.enabled = true;
    b.env.options.max_bytes = 20;
    log.lines.clear();
    r = run_idle(b.env, "safe-idle", "x");
    CHECK_MSG(r.outcome == Outcome::TooBig && log.has("NOT copied") && log.has("max_mib"), log.all());
    b.env.options.max_bytes = uint64_t{1} << 40;
    g_fake_free = 100;
    CHECK(run_idle(b.env, "safe-idle", "x").outcome == Outcome::NoRoom);
    reset_hooks();
    g_fail_at = 2;
    log.lines.clear();
    r = run_idle(b.env, "safe-idle", "x");
    CHECK_MSG(r.outcome == Outcome::Failed && log.has("NOT copied") && log.has("injected read failure"), log.all());
    CHECK(backups_in(b.env.root).empty());
#ifndef _WIN32
    reset_hooks();
    const int held = ::open((b.env.root / ".lock").c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0644);
    CHECK(held >= 0 && ::flock(held, LOCK_EX | LOCK_NB) == 0);
    CHECK(run_idle(b.env, "safe-idle", "x").outcome == Outcome::Failed && g_copied == 0);
    ::close(held);
#endif
    reset_hooks();
    CHECK(run_idle(b.env, "safe-idle", "x").outcome == Outcome::Made);
    CHECK(client_sources(b.c) == before);

    // a dedicated server whose save folder is its game folder: the world and Kiln's records of it, nothing else of the game
    const fs::path s = fresh("idle-server");
    put(s / "enshrouded_server.json", R"({"saveDirectory": "."})");
    put(s / "enshrouded_server.exe", "the game");
    put(s / "world0.ksd", world_bytes(kWorldA, 3, 10, "server world"));
    put(s / "backup" / "world0.ksd.backup-0", world_bytes(kWorldA, 3, 10, "server world"));
    record(s / "kiln" / "data" / "worlds", kWorldA, 3, 10, nullptr, kPlaced);
    put(s / "kiln" / "backups" / "mine" / "world0.ksd", world_bytes(kWorldA, 3, 10, "server world"));
    put(s / "3ad85aea", world_bytes(kWorldB, 5, 20, "a world under another file name"));
    record(s / "kiln" / "data" / "worlds", kWorldB, 5, 20, nullptr, kPlaced);
    r = run_idle(env_for(s, server_folders(s), kSha1, &log, "server"), "safe-idle", "x");
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome == Outcome::Made) {
        std::set<std::string> got = copied(r.folder);
        CHECK_MSG(got.size() == 6 && got.count("savegame/world0.ksd") == 1 && got.count("savegame/3ad85aea") == 1 && json::parse(read(r.folder / "backup.json"))["gameId"] == "server", join(got));
    }
}

static void test_one_loaded_world() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("world", &log);
    const Snapshot before = client_sources(m.c);
    WorldCopy w;
    w.world = kWorldB;
    w.revision = 7;
    w.unix_s = 2000;
    w.file = m.remote / "world1.ksd";
    w.note = "Before drawers went missing";
    w.missing = {"moredrawers:drawer"};
    Result r = run_world(m.env, w);
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome != Outcome::Made) return;
    json j = json::parse(read(r.folder / "backup.json"));
    CHECK(j["note"] == "Before drawers went missing" && !j.contains("withoutMods") && !j.contains("newBuild") && j["reason"] == "launch");
    CHECK(j["missingContent"]["missing"] == json::array({"moredrawers:drawer"}) && j["missingContent"]["worlds"][0]["world"] == kWorldB);
    std::set<std::string> got = copied(r.folder);
    CHECK_MSG(got.count("steam-111/world1.ksd") == 1 && got.count("kiln-terrain/" + std::string(kWorldB) + "/mod.json") == 1, join(got));
    for (const std::string& f : got) CHECK_MSG(f == "steam-111/world1.ksd" || (f.rfind("kiln-", 0) == 0 && f.find(kWorldB) != std::string::npos), f);
    // all of Kiln.Saves' folder of that world (its manifests and blobs, carried items' records among them): going back to the
    // copy is then a restored backup for them
    size_t saves_files = 0;
    for (const auto& e : fs::recursive_directory_iterator(m.data / "worlds" / kWorldB))
        if (e.is_regular_file()) {
            ++saves_files;
            const std::string rel = "kiln-worlds/" + fs::relative(e.path(), m.data / "worlds").generic_string();
            CHECK_MSG(got.count(rel) == 1, rel + " is not in " + join(got));
        }
    CHECK(saves_files >= 2);
    CHECK(client_sources(m.c) == before);
    // asked again for the same save: the copy that is there
    g_now += 5;
    Result again = run_world(m.env, w);
    CHECK(again.outcome == Outcome::Done && again.folder == r.folder);

    // the id in another spelling, a time Kiln does not know, a local world below the folder's top
    WorldCopy c;
    c.world = "0A1B2C3D-0000-4000-8000-00000000000C";
    c.revision = 6;
    c.file = m.c.saved / "keen games" / "Enshrouded" / "default" / "world2.ksd";
    g_now += 5;
    r = run_world(m.env, c);
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome == Outcome::Made) CHECK(copied(r.folder).count("local/default/world2.ksd") == 1);

    // not the save the game loaded: refused, nothing left (a later save, another world, no world, a file elsewhere)
    const size_t have = backups_in(m.env.root).size();
    g_now += 5;
    WorldCopy bad = w;
    put(m.remote / "world1.ksd", world_bytes(kWorldB, 8, 2100, "saved since"));
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    // the same revision saved at another time (a backup put back and played on): not the save that was loaded either
    bad.revision = 8;
    bad.unix_s = 2099;
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    bad = w;
    bad.world = kWorldA;
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    bad.world = "no id";
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    // Kiln could not tell the world, only its file: the file's own header says which save it is. Kiln has no record of that
    // save with things from mods: nothing to keep. It has one: copied
    bad.world = "";
    bad.revision = bad.unix_s = 0;
    CHECK_MSG(run_world(m.env, bad).outcome == Outcome::Nothing && log.has("no record of things from mods"), log.all());
    CHECK(backups_in(m.env.root).size() == have);
    Modded u = modded_fixture("world-unknown", &log);
    WorldCopy unknown;
    unknown.file = u.remote / "world0.ksd";
    r = run_world(u.env, unknown);
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome == Outcome::Made) CHECK(json::parse(read(r.folder / "backup.json"))["missingContent"]["worlds"][0]["revision"] == 40);
    bad = w;
    bad.file = g_scratch / "elsewhere" / "world1.ksd";
    put(bad.file, world_bytes(kWorldB, 7, 2000, "B"));
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    // saved while it was copied (the hook stands for the game's write): the header differs afterwards, so no copy claims it
    static fs::path target;
    static std::string later;
    target = m.remote / "world1.ksd";
    later = world_bytes(kWorldB, 9, 2200, "saved since");
    put(target, world_bytes(kWorldB, 8, 2100, "saved since"));
    bad = w;
    bad.revision = 8;
    bad.unix_s = 2100;
    g_copy_hook = [](const fs::path& src) {
        if (src == target) return;  // after the world itself, while Kiln's records are copied
        std::ofstream(target, std::ios::binary | std::ios::trunc) << later;
    };
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    // emptied and not written yet, as the game begins its write: no header at all
    put(target, world_bytes(kWorldB, 8, 2100, "saved since"));
    later.clear();
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    CHECK(backups_in(m.env.root).size() == have);
    nothing_left(m.env.root);
    // saved whole after the check before the copy, and before the world itself is copied: the copy and the file read the same,
    // but it is not the save that was loaded; only the copy's own header tells
    put(target, world_bytes(kWorldB, 8, 2100, "saved since"));
    later = world_bytes(kWorldB, 9, 2200, "saved since");
    static int tries;
    tries = 0;
    g_copy_hook = [](const fs::path& src) {
        if (src == target) ++tries;
        if (src != target || later.empty()) return;  // the world itself, once
        std::ofstream(target, std::ios::binary | std::ios::trunc) << later;
        later.clear();
    };
    CHECK(run_world(m.env, bad).outcome == Outcome::Failed);
    CHECK_MSG(tries == 1, std::to_string(tries));  // the file is another save now: not tried again
    CHECK(backups_in(m.env.root).size() == have);
    nothing_left(m.env.root);
    g_copy_hook = [](const fs::path& src) {
        if (src == target) return;
        std::ofstream(target, std::ios::binary | std::ios::trunc) << later;
    };
    // written by somebody who does not begin with the header: the same size and header, other bytes. The first try is
    // thrown away, the second has the file as it is
    put(target, world_bytes(kWorldB, 8, 2100, "saved since"));
    later = world_bytes(kWorldB, 8, 2100, "saved sinCE");
    r = run_world(m.env, bad);
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome == Outcome::Made) CHECK(read(r.folder / "steam-111" / "world1.ksd") == later);
    nothing_left(m.env.root);
    g_copy_hook = &copy_hook;
    put(target, world_bytes(kWorldB, 9, 2200, "saved since"));
    // one of Kiln's records changes meanwhile (a service saved its table at the load): the world is still copied
    g_change_at = 2;
    g_copied = 0;
    bad.revision = 9;
    bad.unix_s = 2200;
    CHECK_MSG(run_world(m.env, bad).outcome == Outcome::Made, log.all());
#ifndef _WIN32
    // the copy on the disk is not what was written (a disk or a scanner that loses it; a link to /dev/null stands for it).
    // Nothing but the read-back looks at the copy of Kiln's records: refused at every try, nothing left
    static fs::path root, record;
    root = m.env.root;
    record = m.data / "kiln.terrain" / kWorldB / "mod.json";
    g_copy_hook = [](const fs::path& src) {
        if (src != record) return;
        for (const auto& e : fs::directory_iterator(root)) {
            const std::string n = e.path().filename().string();
            if (n.size() < 8 || n.compare(n.size() - 8, 8, ".partial") != 0) continue;
            const fs::path dst = e.path() / "kiln-terrain" / kWorldB / "mod.json";
            fs::create_directories(dst.parent_path());
            fs::create_symlink("/dev/null", dst);
        }
    };
    const size_t had = backups_in(m.env.root).size();
    g_now += 5;
    put(target, world_bytes(kWorldB, 10, 2300, "saved since"));
    bad.revision = 10;
    bad.unix_s = 2300;
    log.lines.clear();
    r = run_world(m.env, bad);
    CHECK_MSG(r.outcome == Outcome::Failed && log.has("after the copy"), log.all());
    CHECK(backups_in(m.env.root).size() == had);
    nothing_left(m.env.root);
    g_copy_hook = &copy_hook;
#endif
}

// A disk that fills up while a big world is copied (a limit on the size of a file stands for it): the half copy is removed,
// the reason is told, and the world is as it was.
static void test_a_disk_that_fills_up() {
#ifndef _WIN32
    reset_hooks();
    Log log;
    Modded m = modded_fixture("disk-full", &log);
    const std::string big = world_bytes(kWorldB, 7, 2000, std::string(3u << 20, 'b'));
    put(m.remote / "world1.ksd", big);
    WorldCopy w;
    w.world = kWorldB, w.revision = 7, w.unix_s = 2000, w.file = m.remote / "world1.ksd";
    std::signal(SIGXFSZ, SIG_IGN);
    rlimit before{};
    CHECK(::getrlimit(RLIMIT_FSIZE, &before) == 0);
    rlimit small = before;
    small.rlim_cur = 2u << 20;
    const auto untouched = [&] { return backups_in(m.env.root).empty() && read(w.file) == big; };
    // there is room and the disk still takes no more: every try ends there
    CHECK(::setrlimit(RLIMIT_FSIZE, &small) == 0);
    Result r = run_world(m.env, w);
    CHECK_MSG(r.outcome == Outcome::Failed && r.why.find("the disk refused it") != std::string::npos, r.why);
    CHECK(log.has("NOT copied") && untouched());
    nothing_left(m.env.root);
    // it is full after the check for room: the next try does not begin
    g_copy_hook = [](const fs::path&) { g_fake_free = 4096; };
    r = run_world(m.env, w);
    CHECK_MSG(r.outcome == Outcome::NoRoom && r.why.find("0.0 MiB free on the disk") != std::string::npos, r.why);
    CHECK(untouched());
    nothing_left(m.env.root);
    // the copy for a new game version has one try
    reset_hooks();
    g_copy_hook = [](const fs::path&) { g_fake_free = 4096; };
    r = run(m.env);
    CHECK_MSG(r.outcome == Outcome::Failed && r.why.find("the disk is full, 0.0 MiB free") != std::string::npos, r.why);
    CHECK(untouched());
    nothing_left(m.env.root);
    CHECK(::setrlimit(RLIMIT_FSIZE, &before) == 0);
    reset_hooks();
    CHECK(run_world(m.env, w).outcome == Outcome::Made);
    g_copy_hook = &copy_hook;
#endif
}

static void test_the_two_kinds_keep_their_own() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("kinds", &log);
    m.env.options.keep = 2;
    const Result lost = run_idle(m.env, "unverified", "x");
    CHECK(lost.outcome == Outcome::Made);
    // three new game versions later (keep 2): the copy from before the loss is still there, and it counts for nobody else
    for (const std::string& exe : {kSha2, kSha3, kSha4}) {
        g_now += 3600;
        m.env.exe_sha256 = exe;
        CHECK(run(m.env).outcome == Outcome::Made);
    }
    CHECK_MSG(fs::exists(lost.folder / "backup.json"), "the copy from before the loss was pruned");
    CHECK(backups_in(m.env.root).size() == 3);
    // many more of world A: its newest ten stay, B's only one and the new-version copies too
    WorldCopy b;
    b.world = kWorldB, b.revision = 7, b.unix_s = 2000, b.file = m.remote / "world1.ksd";
    put(b.file, world_bytes(kWorldB, 7, 2001, "B as no other backup has it"));
    b.unix_s = 2001;
    g_now += 3600;
    const Result only = run_world(m.env, b);
    CHECK_MSG(only.outcome == Outcome::Made, log.all());
    std::vector<fs::path> of_a;
    for (uint32_t i = 0; i < 12; ++i) {
        WorldCopy a;
        a.world = kWorldA, a.revision = 60 + i, a.file = m.remote / "world0.ksd";
        put(a.file, world_bytes(kWorldA, a.revision, 0, "A"));
        g_now += 3600;
        const Result r = run_world(m.env, a);
        CHECK_MSG(r.outcome == Outcome::Made, log.all());
        of_a.push_back(r.folder);
    }
    size_t left = 0;
    for (const auto& f : of_a) left += fs::exists(f);
    // the idle start's copy is A's first: it stays (test_the_first_copy_of_a_loss_stays)
    CHECK_MSG(left == 10 && !fs::exists(of_a[0]) && !fs::exists(of_a[1]) && fs::exists(lost.folder), std::to_string(left));
    CHECK(fs::exists(only.folder));
    CHECK(backups_in(m.env.root).size() == 10 + 1 + 2 + 1);
}

// A world loaded without a mod again and again, with the mod in between (two profiles, a mod that fails now and then): every
// start without it makes a copy, and each later one already misses what the first loss took. The first copy of the world, and
// the first that names something missing, never go; past them the newest ten stay.
static void test_the_first_copy_of_a_loss_stays() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("first-of-a-loss", &log);
    std::vector<fs::path> made;
    for (uint32_t i = 0; i < 14; ++i) {
        WorldCopy a;
        a.world = kWorldA, a.revision = 60 + i, a.file = m.remote / "world0.ksd";
        if (i > 0) a.missing = {"chestmod:big_chest"};  // the first: the copy once after the update (nothing known to be missing)
        put(a.file, world_bytes(kWorldA, a.revision, 0, i == 1 ? "A with the chest" : "A"));
        g_now += 3600;
        const Result r = run_world(m.env, a);
        CHECK_MSG(r.outcome == Outcome::Made, log.all());
        made.push_back(r.folder);
    }
    CHECK_MSG(fs::exists(made[0] / "backup.json"), "the world's first copy was pruned");
    CHECK_MSG(fs::exists(made[1] / "backup.json") && read(made[1] / "steam-111" / "world0.ksd") == world_bytes(kWorldA, 61, 0, "A with the chest"),
              "the first copy of the loss was pruned");
    CHECK(!fs::exists(made[2]) && !fs::exists(made[3]));
    for (size_t i = 4; i < made.size(); ++i) CHECK_MSG(fs::exists(made[i]), made[i].string());
    CHECK(backups_in(m.env.root).size() == 2 + 10);
}

// A world whose record Kiln cannot read or compare is copied at every start after a save (Kiln.Content's "unknown"), and
// nothing in it says what is missing. The first such copy may be the only one with what a mod missing at that start took: it
// stays like the first copy of a loss.
static void test_a_copy_kiln_could_not_judge_counts_as_a_loss() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("could-not-judge", &log);
    std::vector<fs::path> made;
    for (uint32_t i = 0; i < 14; ++i) {
        WorldCopy a;
        a.world = kWorldA, a.revision = 60 + i, a.file = m.remote / "world0.ksd";
        a.unknown = i > 0;  // the first: the copy once after the update; then every start could not judge the world
        put(a.file, world_bytes(kWorldA, a.revision, 0, i == 1 ? "A with the chest" : "A"));
        record(m.data / "worlds", kWorldA, a.revision, 0, kItems, nullptr);  // saved with things from mods
        g_now += 3600;
        const Result r = run_world(m.env, a);
        CHECK_MSG(r.outcome == Outcome::Made, log.all());
        made.push_back(r.folder);
        if (i > 1) continue;
        const json mc = json::parse(read(r.folder / "backup.json"), nullptr, false)["missingContent"];
        CHECK_MSG(mc.contains("unknown") == (i == 1) && mc["missing"].empty(), mc.dump());
    }
    CHECK_MSG(fs::exists(made[1] / "backup.json") && read(made[1] / "steam-111" / "world0.ksd") == world_bytes(kWorldA, 61, 0, "A with the chest"),
              "the first copy Kiln could not judge was pruned");
    CHECK(fs::exists(made[0] / "backup.json") && !fs::exists(made[2]) && !fs::exists(made[3]));
    CHECK(backups_in(m.env.root).size() == 2 + 10);
}

// A world copied at a start Kiln could not judge, and at another start for a known loss, in either order: the first copy of
// each kind stays. Each may be the only copy with what a mod took at its start, and neither takes the other's place (the copy
// that names the missing mod went after ten more when an earlier start had not been judged).
static void test_the_first_unknown_and_the_first_loss_both_stay() {
    for (const bool unknown_first : {true, false}) {
        reset_hooks();
        Log log;
        Modded m = modded_fixture(unknown_first ? "unknown-then-loss" : "loss-then-unknown", &log);
        const auto bytes = [](uint32_t i) { return world_bytes(kWorldA, 60 + i, 0, i == 1 || i == 2 ? "A with chest " + std::to_string(i) : "A"); };
        std::vector<fs::path> made;
        for (uint32_t i = 0; i < 15; ++i) {
            WorldCopy a;
            a.world = kWorldA, a.revision = 60 + i, a.file = m.remote / "world0.ksd";
            // 0: the copy once after the update; 1 and 2: the first of each kind; then starts Kiln could not judge
            if (i == (unknown_first ? 2u : 1u)) a.missing = {"chestmod:big_chest"};
            else a.unknown = i > 0;
            put(a.file, bytes(i));
            record(m.data / "worlds", kWorldA, a.revision, 0, kItems, nullptr);
            g_now += 3600;
            const Result r = run_world(m.env, a);
            CHECK_MSG(r.outcome == Outcome::Made, log.all());
            made.push_back(r.folder);
        }
        for (const uint32_t i : {0u, 1u, 2u})
            CHECK_MSG(fs::exists(made[i] / "backup.json") && read(made[i] / "steam-111" / "world0.ksd") == bytes(i),
                      std::string(unknown_first ? "unknown first: " : "loss first: ") + "copy " + std::to_string(i) + " was pruned");
        CHECK(!fs::exists(made[3]) && !fs::exists(made[4]));
        CHECK_MSG(backups_in(m.env.root).size() == 3 + 10, std::to_string(backups_in(m.env.root).size()));
    }
}

// Kiln.Content could not judge a world (its record could not be read or compared there): the core reads Kiln's record of that
// save itself, as for a world Kiln could not tell apart. Nothing from mods in it (a player without mods), or no record of that
// save: no copy, so such starts neither fill the disk nor keep a copy for good.
static void test_a_world_kiln_could_not_judge_is_copied_only_with_things_from_mods() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("could-not-judge-nothing", &log);
    WorldCopy b;  // B: saved by Kiln, with nothing from mods
    b.world = kWorldB, b.revision = 7, b.unix_s = 2000, b.file = m.remote / "world1.ksd", b.unknown = true;
    Result r = run_world(m.env, b);
    CHECK_MSG(r.outcome == Outcome::Nothing && log.has("no record of things from mods"), log.all());
    WorldCopy c;  // C: saved by the game without Kiln since Kiln's record of it
    c.world = kWorldC, c.revision = 6, c.file = m.c.saved / "keen games" / "Enshrouded" / "default" / "world2.ksd", c.unknown = true;
    CHECK_MSG(run_world(m.env, c).outcome == Outcome::Nothing, log.all());
    CHECK(backups_in(m.env.root).empty());
    WorldCopy a;  // A: saved with things from mods
    a.world = kWorldA, a.revision = 40, a.unix_s = 1000, a.file = m.remote / "world0.ksd", a.unknown = true;
    r = run_world(m.env, a);
    CHECK_MSG(r.outcome == Outcome::Made, log.all());
    if (r.outcome == Outcome::Made) CHECK(json::parse(read(r.folder / "backup.json"))["missingContent"]["unknown"] == true);
    // what Kiln.Content judged is not asked again: a known loss of B is copied
    b.unknown = false, b.missing = {"chestmod:big_chest"};
    CHECK_MSG(run_world(m.env, b).outcome == Outcome::Made, log.all());
}

// A loss is "done" only in a copy that keeps it as a copy made for a loss would be kept. Not in a new-version backup: those go
// with the newest `keep` of their kind, and the first start of a game version Kiln does not know is when mods most often go
// missing (its backup, made at that very start, has every world as it was loaded). Nor in a copy Kiln could not judge, which
// goes with the newest ten: the world would have no first copy of the loss. Each time the copy that names the loss is made,
// and it is there when nothing else has what the mod took.
static void test_a_loss_has_a_copy_of_its_own() {
    reset_hooks();
    Log log;
    const std::string chests = world_bytes(kWorldA, 40, 1000, "chests of A");
    const auto held = [&](const fs::path& root) {
        for (const fs::path& b : backups_in(root))
            if (read(b / "steam-111" / "world0.ksd") == chests) return true;
        return false;
    };
    // the first start of a game version: its backup, then the world loaded without a mod (Kiln.Content) or a start without
    // mods (the player said No to the version); the save then drops the things, and three more game versions come
    for (const bool idle : {false, true}) {
        Modded m = modded_fixture(idle ? "loss-at-new-version-idle" : "loss-at-new-version", &log);
        CHECK(run(m.env).outcome == Outcome::Made);
        Result r;
        if (idle) {
            r = run_idle(m.env, "unverified", "x");
        } else {
            WorldCopy a;
            a.world = kWorldA, a.revision = 40, a.unix_s = 1000, a.file = m.remote / "world0.ksd", a.missing = {"chestmod:big_chest"};
            r = run_world(m.env, a);
        }
        CHECK_MSG(r.outcome == Outcome::Made, std::string(idle ? "idle: " : "loaded: ") + outcome_name(r.outcome) + "\n" + log.all());
        put(m.remote / "world0.ksd", world_bytes(kWorldA, 41, 1100, "A without its chests"));
        for (const std::string& exe : {kSha2, kSha3, kSha4}) {
            g_now += 86400;
            m.env.exe_sha256 = exe;
            CHECK(run(m.env).outcome == Outcome::Made);
        }
        CHECK_MSG(held(m.env.root), std::string(idle ? "idle: " : "loaded: ") + "no backup has A as it was loaded with the chests");
    }
    // a start Kiln could not judge copied the world (not its first such copy), the game was closed without a save, and the next
    // start misses a mod: the loss has its own copy, and it outlives the newest ten
    Modded m = modded_fixture("loss-after-unknown", &log);
    const auto ask = [&](uint32_t rev, const std::string& rest, bool unknown, bool loss) {
        WorldCopy a;
        a.world = kWorldA, a.revision = rev, a.file = m.remote / "world0.ksd", a.unknown = unknown;
        if (loss) a.missing = {"chestmod:big_chest"};
        put(a.file, world_bytes(kWorldA, rev, 0, rest));
        record(m.data / "worlds", kWorldA, rev, 0, kItems, nullptr);
        g_now += 3600;
        return run_world(m.env, a);
    };
    CHECK(ask(60, "A", false, false).outcome == Outcome::Made);  // the copy once after the update
    CHECK(ask(61, "A", true, false).outcome == Outcome::Made);   // the first copy Kiln could not judge
    const Result unknown = ask(62, "A with the chest", true, false);
    CHECK(unknown.outcome == Outcome::Made);
    const Result loss = ask(62, "A with the chest", false, true);  // the same save, not saved since: the mod is missing now
    CHECK_MSG(loss.outcome == Outcome::Made && loss.folder != unknown.folder, std::string(outcome_name(loss.outcome)) + "\n" + log.all());
    for (uint32_t i = 0; i < 12; ++i) CHECK(ask(63 + i, "A", true, false).outcome == Outcome::Made);
    bool kept = false;
    for (const fs::path& b : backups_in(m.env.root)) kept = kept || read(b / "steam-111" / "world0.ksd") == world_bytes(kWorldA, 62, 0, "A with the chest");
    CHECK_MSG(kept, "no backup has A with the chest");
    CHECK(!fs::exists(unknown.folder));  // the unknown copy of that save went with the newest ten
    // asked again for that save as a loss: the copy made for it
    const Result again = ask(62, "A with the chest", false, true);
    CHECK(again.outcome == Outcome::Done && again.folder == loss.folder);
}

// A second mod missing at a later start (or a start without mods, then one mod) has things that no earlier copy has: the first
// copy of each loss stays, by mod, and a mod that comes and goes at every start after it does not push it out. A thing of no
// known mod ("?:name") is one of its own: two of them may be of two mods. A loss is "done" only in a copy made for it: one
// made for another mod's loss may not be kept.
static void test_each_mod_keeps_the_first_copy_of_its_loss() {
    for (const int order : {0, 1, 2}) {
        const bool idle_first = order == 1, no_mod = order == 2;
        reset_hooks();
        Log log;
        Modded m = modded_fixture(idle_first ? "two-losses-idle" : no_mod ? "two-losses-no-mod" : "two-losses", &log);
        const std::string tag = idle_first ? "idle first: " : no_mod ? "no mod: " : "two mods: ";
        const auto bytes = [](uint32_t i) { return world_bytes(kWorldA, 60 + i, 0, i == 1 || i == 2 ? "A with the things of loss " + std::to_string(i) : "A"); };
        std::vector<fs::path> made;
        for (uint32_t i = 0; i < 15; ++i) {
            put(m.remote / "world0.ksd", bytes(i));
            record(m.data / "worlds", kWorldA, 60 + i, 0, kItems, nullptr);
            g_now += 3600;
            Result r;
            if (i == 1 && idle_first) {
                r = run_idle(m.env, "no-mods", "x");
            } else {
                WorldCopy a;
                a.world = kWorldA, a.revision = 60 + i, a.file = m.remote / "world0.ksd";
                // 0: the copy once after the update; 1: amod's things go (or a start without mods); 2: bmod's; then bmod comes
                // and goes (its id in any case). No mod: two things of no known mod, then the second comes and goes
                if (i == 1) a.missing = {no_mod ? "?:chest" : "amod:chest"};
                if (i >= 2) a.missing = no_mod ? std::vector<std::string>{"?:bench"} : std::vector<std::string>{i == 2 ? "BMod:bench" : "bmod:bench", "bmod:lamp"};
                r = run_world(m.env, a);
            }
            CHECK_MSG(r.outcome == Outcome::Made, tag + std::to_string(i) + "\n" + log.all());
            made.push_back(r.folder);
        }
        for (const uint32_t i : {0u, 1u, 2u})
            CHECK_MSG(fs::exists(made[i] / "backup.json") && read(made[i] / "steam-111" / "world0.ksd") == bytes(i), tag + "copy " + std::to_string(i) + " was pruned");
        CHECK(!fs::exists(made[3]) && !fs::exists(made[4]));
        CHECK_MSG(backups_in(m.env.root).size() == 3 + 10, std::to_string(backups_in(m.env.root).size()));
    }
    // amod is missing, the game closes before a save, and the next start misses bmod: the same save, but a loss of its own
    reset_hooks();
    Log log;
    Modded m = modded_fixture("two-losses-one-save", &log);
    WorldCopy a;
    a.world = kWorldA, a.revision = 40, a.unix_s = 1000, a.file = m.remote / "world0.ksd", a.missing = {"amod:chest"};
    const Result of_a = run_world(m.env, a);
    CHECK(of_a.outcome == Outcome::Made);
    g_now += 60;
    a.missing = {"bmod:bench"};
    const Result of_b = run_world(m.env, a);
    CHECK_MSG(of_b.outcome == Outcome::Made && of_b.folder != of_a.folder, std::string(outcome_name(of_b.outcome)) + "\n" + log.all());
    g_now += 60;
    a.missing = {"BMOD:lamp"};  // bmod again, another of its things, the same save: its copy (a mod's id in any case)
    const Result again = run_world(m.env, a);
    CHECK_MSG(again.outcome == Outcome::Done && again.folder == of_b.folder, outcome_name(again.outcome));
    // things of no known mod, the same save: each has a copy of its own, and is done in it
    g_now += 60;
    a.missing = {"?:chest"};
    const Result of_x = run_world(m.env, a);
    g_now += 60;
    a.missing = {"?:bench"};
    const Result of_y = run_world(m.env, a);
    CHECK_MSG(of_x.outcome == Outcome::Made && of_y.outcome == Outcome::Made && of_y.folder != of_x.folder,
              std::string(outcome_name(of_x.outcome)) + " " + outcome_name(of_y.outcome) + "\n" + log.all());
    g_now += 60;
    a.missing = {"amod:chest", "?:chest"};  // two copies have the world as it is, neither made for both: one more
    const Result both = run_world(m.env, a);
    CHECK(both.outcome == Outcome::Made);
    g_now += 60;
    a.missing = {"?:chest"};  // one of them: done in the newest copy made for it, which may name more
    const Result x_again = run_world(m.env, a);
    CHECK(x_again.outcome == Outcome::Done && x_again.folder == both.folder);
}

// A start Kiln could not judge is "done" only in a copy made because Kiln could not judge the world. Here the world was
// copied for a mod that was missing again (no first of anything, so only among the newest ten), the game was closed before
// a save, and the next start could not judge it: whatever is missing then is only in that copy. The start has a copy of its
// own, the world's first copy Kiln could not judge, and it outlives the newest ten. Both ways Kiln asks: a world it names
// (Kiln.Content could not read or compare its record) and one it could not tell apart (only its file).
static void test_a_start_kiln_could_not_judge_has_a_copy_of_its_own() {
    for (const bool blind : {false, true}) {
        reset_hooks();
        Log log;
        Modded m = modded_fixture(blind ? "unknown-after-loss-blind" : "unknown-after-loss", &log);
        const std::string tag = blind ? "blind: " : "named: ";
        const auto ask = [&](uint32_t rev, const std::string& rest, bool unknown, bool loss) {
            WorldCopy a;
            a.world = unknown && blind ? "" : kWorldA, a.revision = unknown && blind ? 0 : rev, a.file = m.remote / "world0.ksd";
            a.unknown = unknown;
            if (loss) a.missing = {"amod:chest"};
            put(a.file, world_bytes(kWorldA, rev, 0, rest));
            record(m.data / "worlds", kWorldA, rev, 0, kItems, nullptr);
            g_now += 3600;
            return run_world(m.env, a);
        };
        CHECK(ask(60, "A", false, false).outcome == Outcome::Made);              // the copy once after the update
        CHECK(ask(61, "A with amod's chest", false, true).outcome == Outcome::Made);  // amod's first loss
        const Result loss = ask(62, "A with bmod's bench", false, true);         // amod missing again: no first
        CHECK(loss.outcome == Outcome::Made);
        const Result unknown = ask(62, "A with bmod's bench", true, false);     // not saved since; Kiln cannot judge it now
        CHECK_MSG(unknown.outcome == Outcome::Made && unknown.folder != loss.folder,
                  tag + outcome_name(unknown.outcome) + " " + unknown.folder.string() + "\n" + log.all());
        for (uint32_t i = 0; i < 12; ++i) CHECK(ask(63 + i, "A", false, true).outcome == Outcome::Made);  // amod comes and goes
        bool kept = false;
        for (const fs::path& b : backups_in(m.env.root)) kept = kept || read(b / "steam-111" / "world0.ksd") == world_bytes(kWorldA, 62, 0, "A with bmod's bench");
        CHECK_MSG(kept, tag + "no backup has A with bmod's bench");
        CHECK(!fs::exists(loss.folder));  // amod's second copy went with the newest ten
        // asked again for that save, Kiln still unable to judge it: the copy made for that
        const Result again = ask(62, "A with bmod's bench", true, false);
        CHECK_MSG(again.outcome == Outcome::Done && again.folder == unknown.folder, tag + outcome_name(again.outcome));
    }
}

// Per-world files (`kiln.build/transient/<world>.bin/.log` and `spawn/<world>.json`) travel under `worldFiles`
// in run(), run_idle(), and run_world(), never inside `entries`, with temp/broken/unknown files excluded, pair-change
// detection, and disk-full/write-failure cleanup.
static void test_world_files_copied_filtered_and_checked() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("world-files", &log);
    const fs::path tr = m.data / "kiln.build" / "transient";
    const fs::path sp = m.data / "spawn";
    put(tr / (std::string(kWorldA) + ".bin"), "A-snap");
    put(tr / (std::string(kWorldA) + ".log"), "A-log");
    put(sp / (std::string(kWorldA) + ".json"), R"({"a":1})");
    put(tr / (std::string(kWorldB) + ".bin"), "B-snap");
    put(sp / (std::string(kWorldB) + ".json"), R"({"b":1})");
    // Must be ignored:
    put(tr / (std::string(kWorldA) + ".bin.tmp"), "tmp");
    put(tr / (std::string(kWorldA) + ".bin.bad"), "bad");
    put(tr / (std::string(kWorldA) + ".bin.before-restore-20261224T000000Z"), "aside");
    put(sp / (std::string(kWorldA) + ".json.broken"), "broken");
    put(sp / "unknown-world.json", R"({"u":1})");

    const auto wf_map = [](const fs::path& backup) {
        std::map<std::string, std::string> out;
        const json j = json::parse(read(backup / "backup.json"));
        CHECK(j.contains("worldFiles") && j["worldFiles"].is_array());
        for (const auto& e : j["entries"]) {
            CHECK(e["dir"] != "kiln-transient" && e["dir"] != "kiln-spawn");
        }
        for (const auto& e : j["worldFiles"]) {
            const std::string key = e["dir"].get<std::string>() + "/" + e["rel"].get<std::string>();
            const std::string text = read(backup / e["dir"].get<std::string>() / e["rel"].get<std::string>());
            CHECK_MSG(e["size"] == text.size() && e["sha256"] == sha(text), key);
            out[key] = text;
        }
        return out;
    };

    // 1. run() copies all valid world files for all worlds and excludes temp/broken/unknown files.
    const Result r_all = run(m.env);
    CHECK_MSG(r_all.outcome == Outcome::Made, log.all());
    const std::map<std::string, std::string> want_all{
        {"kiln-transient/" + std::string(kWorldA) + ".bin", "A-snap"},
        {"kiln-transient/" + std::string(kWorldA) + ".log", "A-log"},
        {"kiln-transient/" + std::string(kWorldB) + ".bin", "B-snap"},
        {"kiln-spawn/" + std::string(kWorldA) + ".json", R"({"a":1})"},
        {"kiln-spawn/" + std::string(kWorldB) + ".json", R"({"b":1})"},
    };
    CHECK(wf_map(r_all.folder) == want_all);

    // 2. run_idle() copies ONLY modded world A's world files, not world B's.
    g_now += 60;
    const Result r_idle = run_idle(m.env, "unverified", "test");
    CHECK_MSG(r_idle.outcome == Outcome::Made, log.all());
    const std::map<std::string, std::string> want_a{
        {"kiln-transient/" + std::string(kWorldA) + ".bin", "A-snap"},
        {"kiln-transient/" + std::string(kWorldA) + ".log", "A-log"},
        {"kiln-spawn/" + std::string(kWorldA) + ".json", R"({"a":1})"},
    };
    CHECK(wf_map(r_idle.folder) == want_a);

    // 3. run_world() copies ONLY world A's world files, and retries when a transient .bin/.log pair mutates once mid-copy.
    g_now += 60;
    WorldCopy wc;
    wc.world = kWorldA;
    wc.revision = 40;
    wc.unix_s = 1000;
    wc.file = m.remote / "world0.ksd";
    wc.missing = {"amod:chest"};
    int mut_once = 0;
    g_on_copy = [&](const fs::path& src) {
        if (src == tr / (std::string(kWorldA) + ".log") && mut_once++ == 0) {
            // Mutate .bin after it was already copied so verify_transient_pairs catches the torn generation.
            put(tr / (std::string(kWorldA) + ".bin"), "A-snap-gen2");
        }
    };
    const Result r_world = run_world(m.env, wc);
    g_on_copy = nullptr;
    CHECK_MSG(r_world.outcome == Outcome::Made && mut_once == 2, log.all());
    auto got_w = wf_map(r_world.folder);
    CHECK(got_w["kiln-transient/" + std::string(kWorldA) + ".bin"] == "A-snap-gen2");
    CHECK(got_w.count("kiln-transient/" + std::string(kWorldB) + ".bin") == 0);

    // 4. Disk-full / write failure while copying a worldFile leaves no .partial and touches no source files.
    g_now += 60;
    const Snapshot before = client_sources(m.c);
    const size_t before_count = backups_in(m.env.root).size();
    wc.missing = {"bmod:lamp"};
    g_on_copy = [&](const fs::path& src) {
        if (src == sp / (std::string(kWorldA) + ".json")) throw std::runtime_error("disk full writing worldFile");
    };
    const Result r_fail = run_world(m.env, wc);
    g_on_copy = nullptr;
    CHECK(r_fail.outcome == Outcome::Failed);
    CHECK(backups_in(m.env.root).size() == before_count);
    CHECK(client_sources(m.c) == before);
    for (const auto& entry : fs::directory_iterator(m.env.root)) {
        const std::string fn = entry.path().filename().string();
        CHECK(fn.size() < 8 || fn.substr(fn.size() - 8) != ".partial");
    }
}

static std::string make_tj_snap(uint64_t gen) {
    auto fnv64 = [](const void* p, size_t n) {
        uint64_t h = 1469598103934665603ull;
        const auto* b = static_cast<const uint8_t*>(p);
        for (size_t i = 0; i < n; ++i) h = (h ^ b[i]) * 1099511628211ull;
        return h;
    };
    std::string s("KLNTRJ02", 8);
    const uint32_t fmt = 2, count = 0;
    s.append(reinterpret_cast<const char*>(&fmt), 4);
    s.append(reinterpret_cast<const char*>(&count), 4);
    s.append(reinterpret_cast<const char*>(&gen), 8);
    const uint64_t sum = fnv64(s.data(), s.size());
    s.append(reinterpret_cast<const char*>(&sum), 8);
    return s;
}

static std::string make_tj_log(uint64_t gen) {
    auto fnv64 = [](const void* p, size_t n) {
        uint64_t h = 1469598103934665603ull;
        const auto* b = static_cast<const uint8_t*>(p);
        for (size_t i = 0; i < n; ++i) h = (h ^ b[i]) * 1099511628211ull;
        return h;
    };
    std::string s("KLNTRL02", 8);
    s.append(reinterpret_cast<const char*>(&gen), 8);
    const uint64_t sum = fnv64(s.data(), s.size());
    s.append(reinterpret_cast<const char*>(&sum), 8);
    return s;
}

static void test_world_files_dedup_and_torn_pair_headers() {
    reset_hooks();
    Log log;
    Modded m = modded_fixture("world-files-dedup", &log);
    const fs::path tr = m.data / "kiln.build" / "transient";
    const fs::path sp = m.data / "spawn";
    put(tr / (std::string(kWorldA) + ".bin"), make_tj_snap(2));
    put(tr / (std::string(kWorldA) + ".log"), make_tj_log(2));
    put(sp / (std::string(kWorldA) + ".json"), R"({"a":1})");

    // 1. First run_idle makes a backup with worldFiles; second with identical files is Done.
    const Result r1 = run_idle(m.env, "unverified", "test");
    CHECK_MSG(r1.outcome == Outcome::Made, log.all());
    g_now += 60;
    const Result r2 = run_idle(m.env, "unverified", "test");
    CHECK_MSG(r2.outcome == Outcome::Done, log.all());

    // 2. Changing ONLY spawn/<world>.json must invalidate copied_before and make a fresh backup.
    put(sp / (std::string(kWorldA) + ".json"), R"({"a":2})");
    g_now += 60;
    const Result r3 = run_idle(m.env, "unverified", "test");
    CHECK_MSG(r3.outcome == Outcome::Made, log.all());

    // 3. An older pre-1.0 backup without worldFiles must NOT count as covering the world in run_world.
    WorldCopy wc;
    wc.world = kWorldA;
    wc.revision = 40;
    wc.unix_s = 1000;
    wc.file = m.remote / "world0.ksd";
    wc.missing = {"amod:chest"};
    g_now += 60;
    const Result r4 = run_world(m.env, wc);
    CHECK_MSG(r4.outcome == Outcome::Made, log.all());
    g_now += 60;
    CHECK_MSG(run_world(m.env, wc).outcome == Outcome::Done, log.all());
    for (const auto& entry : fs::directory_iterator(m.env.root)) {
        if (!entry.is_directory() || entry.path().filename() == "builds") continue;
        const fs::path bj = entry.path() / "backup.json";
        if (!fs::exists(bj)) continue;
        json j = json::parse(read(bj));
        j.erase("worldFiles");
        put(bj, j.dump(2) + "\n");
    }
    g_now += 60;
    const Result r4b = run_world(m.env, wc);
    CHECK_MSG(r4b.outcome == Outcome::Made, log.all());

    // 4. An already-torn .bin(gen 2) + .log(gen 3) pair on disk must warn and STILL make the safety backup
    //    (Journal::load() replays it; refusing would leave the player without a safety copy before a new build/mods-off start).
    put(tr / (std::string(kWorldA) + ".bin"), make_tj_snap(2));
    put(tr / (std::string(kWorldA) + ".log"), make_tj_log(3));
    log.lines.clear();
    g_now += 60;
    const Result r5 = run_idle(m.env, "unverified", "test");
    CHECK_MSG(r5.outcome == Outcome::Made, log.all());
    CHECK_MSG(log.has("newer than its snapshot"), log.all());
}

int main() {
    g_free_bytes_hook = &fake_free;
    g_now_hook = &fake_now;
    g_copy_hook = &copy_hook;
    const char* dir = std::getenv("KILN_SAVE_BACKUP_SCRATCH");
    g_scratch = dir && *dir ? fs::path(dir) : fs::temp_directory_path() / "kiln-save-backup-test";
    const char* fx = std::getenv("KILN_SAVE_BACKUP_FIXTURE");
    g_fixture = fx && *fx ? fs::path(fx) : fs::path("schema/fixtures/save-backup");
    fs::remove_all(g_scratch);
    fs::create_directories(g_scratch);

    test_rel_and_time();
    test_folders();
    test_first_start_copies_once();
    test_keep_newest();
    test_too_big_and_no_room();
    test_nothing_and_off();
    test_failures_leave_nothing();
    test_backup_folder_inside_a_save_folder();
    test_restore_lock();
    test_idle_start_copies_modded_worlds();
    test_idle_start_edges();
    test_one_loaded_world();
    test_a_disk_that_fills_up();
    test_the_two_kinds_keep_their_own();
    test_the_first_copy_of_a_loss_stays();
    test_a_copy_kiln_could_not_judge_counts_as_a_loss();
    test_the_first_unknown_and_the_first_loss_both_stay();
    test_a_world_kiln_could_not_judge_is_copied_only_with_things_from_mods();
    test_a_loss_has_a_copy_of_its_own();
    test_each_mod_keeps_the_first_copy_of_its_loss();
    test_a_start_kiln_could_not_judge_has_a_copy_of_its_own();
    test_world_files_copied_filtered_and_checked();
    test_world_files_dedup_and_torn_pair_headers();

    std::printf("save_backup_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
