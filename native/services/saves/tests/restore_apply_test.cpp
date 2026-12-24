// SPDX-License-Identifier: MIT
#include "../world_save_identity.h"
#include "../restore_transaction.h"
#include <nlohmann/json.hpp>
#include <cassert>
#include <iostream>
#include <unistd.h>
#include <sys/wait.h>

namespace fs = std::filesystem;
using json = nlohmann::json;
using Header = kiln::saves::WorldFileHeader;
const fs::path root = fs::absolute("fixture"), g_backups = root / "backups", g_save_dir = root / "saves",
               g_data_root = root / "data";
bool g_client = false;
std::string stamp_now() { return "20261213-100000"; }
struct Blocked {};
[[noreturn]] void restore_blocked(const std::string&) { throw Blocked{}; }
#define logf(...) ((void)0)
#include "start.inc"
#undef logf

const std::string world = "00000001-0000-0000-0000-000000000000", name = "20261212-140000-game";
const std::string side = "worlds/" + world + "/", slot = "world0.ksd", save = "savegame/" + slot;
const std::string manifest = "manifests/0000000002.pending.json", shadow = "manifests/0000000002-123.json";
const std::string character = "server-characters/account-0000000000000001.ksc";
const fs::path request = g_backups / "restore.json", source = g_backups / name, live = g_data_root / world;
const fs::path index_file = source / "backup.json", cur = g_save_dir / slot;
std::string blob;
const std::string body = R"({"scope":"world/test","keys":{"v":22}})";
std::string upload(std::string bytes = "new character") {
    json h = {{"format", 1}, {"account", "1"}, {"characterId", world}, {"name", "test"},
              {"revision", 1}, {"profile", "fresh"}, {"created", "2026-12-01T00:00:00Z"},
              {"lastSaved", "2026-12-01T00:00:00Z"}, {"playSeconds", 1}, {"sha256", ksaves::restore::digest(bytes)}};
    return h.dump() + "\n" + bytes;
}

void write(const fs::path& path, const std::string& text) {
    fs::create_directories(path.parent_path());
    std::ofstream file(path, std::ios::binary);
    file << text;
    file.close();
    assert(file);
}
std::string read(const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    assert(in);
    return {std::istreambuf_iterator<char>(in), {}};
}
std::string header(int revision, int guid = 1) {
    std::string bytes(50, '\0');
    bytes.replace(0, 4, "SV2C");
    bytes[12] = static_cast<char>(guid);
    bytes[28] = static_cast<char>(revision);
    bytes[32] = 123;
    return bytes;
}
void stage() {
    write(request, json{{"backup", name}, {"worldId", world}, {"revision", 2},
                        {"indexSha256", ksaves::file_sha256(index_file)}}.dump());
}
void index_backup() {
    json rows = json::array();
    uintmax_t total = 0;
    for (const auto& e : fs::recursive_directory_iterator(source)) {
        if (!e.is_regular_file() || e.path() == index_file) continue;
        total += e.file_size();
        rows.push_back({{"path", e.path().lexically_relative(source).generic_string()}, {"size", e.file_size()},
                        {"sha256", ksaves::file_sha256(e.path())}});
    }
    write(index_file, json{{"format", 1}, {"saveFiles", {slot}}, {"worldId", world}, {"worldUnix", 123}, {"revision", 2},
                           {"dataManifest", fs::path(manifest).filename().string()}, {"dataBundles", 1},
                           {"files", rows}, {"bytes", total}}.dump());
    stage();
}
void fixture() {
    fs::remove_all(root);
    write(cur, header(3));
    write(live / shadow, "old exact");
    write(live / manifest, "old pending");
    write(live / character, "old character");
    write(live / "manifests/0000000003-123.json", R"({"bundles":{}})");
    write(source / save, header(2));
    write(source / side / character, upload());
    write(root / "body", body);
    auto sha = ksaves::file_sha256(root / "body");
    blob = "blobs/" + sha.substr(0, 2) + "/" + sha + ".json";
    write(live / blob, std::string(body.size(), 'x'));
    write(source / side / blob, body);
    write(source / side / manifest, json{{"format", 1}, {"state", "pending"}, {"world", world}, {"revision", 2},
          {"bundles", {{"world/test", {{"sha256", sha}, {"size", body.size()}}}}}}.dump());
    index_backup();
}
void replace_bundle(const std::string& scope, const std::string& bytes) {
    const auto sha = ksaves::restore::digest(bytes);
    fs::remove(source / side / blob);
    write(source / side / "blobs" / sha.substr(0, 2) / (sha + ".json"), bytes);
    write(source / side / manifest, json{{"bundles", {{scope, {{"sha256", sha}, {"size", bytes.size()}}}}}}.dump());
    index_backup();
}
json item_bundle() {
    return json::parse(R"({"holders":[{"holder":{"kind":"world","template":"00000001-0000-0000-0000-000000000000","pos":[1,2,3]},
        "records":[{"slot":0,"keys":{},"rec":[4294967295,1,2,3,4,5,6,7,8,-1,10,11]}]}]})");
}
bool old_pair() {
    return read(cur) == header(3) && read(live / shadow) == "old exact" && read(live / manifest) == "old pending" &&
           read(live / character) == "old character" && read(live / blob) == std::string(body.size(), 'x');
}
bool new_pair() {
    return read(cur) == header(2) && !fs::exists(live / shadow) && read(live / manifest) == read(source / side / manifest) &&
           read(live / character) == upload() && read(live / blob) == body;
}
using ksaves::restore::Transaction;
int count, stop_at;
std::vector<std::string> points;
void checkpoint(const char* what) {
    points.emplace_back(what);
    if (++count == stop_at) _exit(73);  // actual child process exit, no cleanup or stack unwinding
}
Transaction transaction() {
    return {g_backups, g_save_dir, g_data_root, [](const fs::path& path) {
        Header h;
        assert(read_header(path, &h));
        return ksaves::restore::Identity{guid_text(h.guid), h.revision, h.unix_s};
    }, checkpoint};
}
void apply() {
    json result;
    transaction().apply(result, stamp_now());
}
void interrupt(int point, bool undo = false) {
    auto pid = fork();
    assert(pid >= 0);
    if (!pid) {
        count = 0;
        stop_at = point;
        if (undo) transaction().recover();
        else apply();
        _exit(1);
    }
    int status = 0;
    assert(waitpid(pid, &status, 0) == pid && WIFEXITED(status) && WEXITSTATUS(status) == 73);
}
const auto safety = g_backups / ("_before-restore-" + stamp_now());
const std::string addition = character + ".1";
void both() {
    fixture();
    write(source / side / addition, upload("rolling"));
    index_backup();
}
void check_copy() {
    assert(read(safety / save) == header(3));
    assert(read(safety / side / shadow) == "old exact");
    assert(read(safety / side / manifest) == "old pending");
    assert(read(safety / side / character) == "old character");
    assert(read(safety / side / "manifests/0000000003-123.json") == R"({"bundles":{}})");
}
void interruptions() {
    both();
    apply();
    assert(new_pair() && !fs::exists(request));
    check_copy();
    const int steps = count;
    const int last = steps - 1;
    assert(points.at(last - 1) == "pair verified" && points.at(last) == "committed");
    for (int i = 1; i <= steps; ++i) {
        both();
        interrupt(i);
        const bool active = fs::exists(transaction().marker());
        if (active || i == steps) check_copy();
        else assert(old_pair());
        // Recovery must be independent of the source, even when interrupted after installing the world.
        if (active) fs::remove_all(source);
        apply_staged_restore();
        assert(!fs::exists(transaction().marker()) && !fs::exists(request));
        if (active) assert(old_pair() && !fs::exists(live / addition));
        else assert(new_pair() && read(live / addition) == upload("rolling"));
        apply_staged_restore();
        assert(active ? old_pair() : new_pair());
    }

    both();
    interrupt(last);
    count = 0;
    transaction().recover();
    const int undo = count;
    assert(undo > 1 && old_pair());
    for (int i = 1; i <= undo; ++i) {
        both();
        interrupt(last);
        interrupt(i, true);
        check_copy();
        apply_staged_restore();
        assert(old_pair() && !fs::exists(live / addition) && !fs::exists(transaction().marker()));
    }
    // A damaged undo copy or journal blocks entry until repaired. Never retire the marker on failure.
    for (auto file : {safety / save, transaction().marker()}) {
        both();
        interrupt(last);
        const auto bytes = read(file);
        write(file, "broken");
        bool stopped = false;
        try { apply_staged_restore(); } catch (const Blocked&) { stopped = true; }
        assert(stopped && fs::exists(transaction().marker()));
        write(file, bytes);
        apply_staged_restore();
        assert(old_pair() && !fs::exists(transaction().marker()));
    }
    // Simulate an ordinary failure after the first sidecar replacement, before the world copy.
    both();
    auto job = transaction();
    job.step = [](const char* what) { if (std::string_view(what) == "replace") fs::remove(source / save); };
    bool failed = false;
    try { json result; job.apply(result, stamp_now()); } catch (const std::exception&) { failed = true; }
    assert(failed && fs::exists(job.marker()) && read(cur) == header(3));
    apply_staged_restore();
    assert(old_pair());
    check_copy();
    std::cout << "PASS " << steps << " interruptions during apply, " << undo << " during recovery\n";
}

int main() {
    int failed = 0;
    auto reject = [&](const char* why, auto damage) {
        fixture();
        damage();
        apply_staged_restore();
        if (!old_pair()) { std::cerr << "FAIL " << why << '\n'; ++failed; }
    };
    reject("truncated backup", [] { write(source / save, "truncated"); index_backup(); });
    reject("world beyond header", [] { write(source / save, header(2) + "damage"); });
    reject("missing manifest", [] { fs::remove(source / side / manifest); });
    reject("same size corruption", [] { write(source / side / blob, std::string(body.size(), 'z')); });
    reject("reindexed corrupt blob", [] { write(source / side / blob, "{}"); index_backup(); });
    reject("changed index", [] { write(index_file, read(index_file) + " "); });
    reject("bad time", [] { auto bytes = header(2); bytes[32] = 9; write(source / save, bytes); index_backup(); });
    reject("invalid entity", [] { replace_bundle("entity/test", R"({"entities":[{"pos":[0,null,2],"keys":{}}]})"); });
    reject("broken template", [] { replace_bundle("entity/test", R"({"entities":[{"template":"bad","pos":[0,1,2],"keys":{}}]})"); });
    reject("bad scope", [] { replace_bundle("character-instances/test", item_bundle().dump()); });
    reject("bad holder metadata", [] { auto doc = item_bundle(); doc["holders"][0]["crowded"] = 1; replace_bundle("instances/test", doc.dump()); });
    reject("bad item metadata", [] { auto doc = item_bundle(); doc["holders"][0]["records"][0]["seen"] = "bad"; replace_bundle("instances/test", doc.dump()); });
    reject("bad witness", [] { auto doc = item_bundle(); doc["holders"][0]["witness"] = json::array(); replace_bundle("instances/test", doc.dump()); });
    reject("slot overflow", [] { auto doc = item_bundle(); doc["holders"][0]["records"][0]["slot"] = UINT32_MAX; replace_bundle("instances/test", doc.dump()); });
    reject("duplicate bundle key", [] { replace_bundle("world/test", R"({"keys":{"v":1,"v":2}})"); });
    reject("duplicate entity key", [] { replace_bundle("entity/test", R"({"entities":[{"pos":[1,2,3],"keys":{"v":1,"v":2}}]})"); });
    reject("duplicate service value", [] { replace_bundle("service/test", R"({"keys":{"v":{"x":1,"x":2}}})"); });
    for (const auto& payload : {std::string(R"({"data":[{"x":1,"x":2}]})"), std::string(64, '[') + "1" + std::string(64, ']')}) {
        fixture();
        replace_bundle("world/test", R"({"keys":{"v":)" + payload + "}}");
        apply_staged_restore();
        if (read(cur) != header(2) || read(live / manifest) != read(source / side / manifest)) {
            std::cerr << "FAIL opaque mod payload " << payload << '\n';
            ++failed;
        }
    }
    reject("unknown format", [] { replace_bundle("world/test", R"({"format":2,"keys":{}})"); });
    reject("trailing bytes", [] { replace_bundle("world/test", body + std::string("\0!", 2)); });
    reject("invalid item", [] { auto doc = item_bundle(); doc["holders"][0]["records"][0]["rec"] = {0}; replace_bundle("instances/test", doc.dump()); });
    fixture();
    replace_bundle("instances/test", item_bundle().dump());
    apply_staged_restore();
    assert(read(cur) == header(2) && read(live / manifest) == read(source / side / manifest));
    reject("partial manifest", [] { write(source / side / manifest, "{}"); index_backup(); });
    reject("unindexed", [] { write(source / side / "extra", "unindexed"); });
    reject("indexed extra", [] { write(source / side / "extra", "indexed"); index_backup(); });
    reject("character", [] { fs::remove(source / side / character); });
    reject("reindexed truncated upload", [] { write(source / side / character, upload() + "!"); index_backup(); });
    reject("wrong account", [] {
        fs::rename(source / side / character, source / side / "server-characters/account-0000000000000002.ksc");
        index_backup();
    });
    reject("truncated rolling copy", [] { write(source / side / addition, "{}\n"); index_backup(); });
    // An older server may have left an unpinned request. These files still
    // have a valid upload checksum but cannot be decoded by the joining player.
    auto legacy = [&](json patch) {
        auto bytes = upload();
        const auto split = bytes.find('\n');
        auto doc = json::parse(bytes.substr(0, split));
        doc.update(patch);
        write(source / side / character, doc.dump() + bytes.substr(split));
        index_backup();
        write(request, json{{"backup", name}, {"worldId", world}, {"revision", 2}}.dump());
    };
    reject("character date", [&] { legacy({{"created", "2026-02-30T00:00:00Z"}}); });
    reject("character play time", [&] { legacy({{"playSeconds", -1}}); });
    reject("character profile", [&] { legacy({{"profile", " "}}); });
    reject("character pending change", [&] { legacy({{"pending", {{"profile", "fresh"}, {"parts", {1, 1}}}}}); });
    reject("character origins", [&] { legacy({{"origins", {{"inventory", "broken"}}}}); });
    fixture();
    auto server = item_bundle();
    server["inventory"] = server["equipment"] = world;
    server["holders"][0]["holder"] = {{"kind", "character"}, {"character", "0000000000000001.00000001000000000000000000000000"}};
    replace_bundle("character-instances/server/0000000000000001.account/test", server.dump());
    legacy({{"created", "2024-02-29T23:59:59.1234567-04:00"}, {"origins", {{"inventory", world}, {"equipment", world}}},
            {"pending", {{"profile", "fresh"}, {"parts", {1, 9}}, {"recreate", false}}}});
    apply_staged_restore();
    assert(read(cur) == header(2) && read(live / character) == read(source / side / character));
    reject("different request", [] { auto r = json::parse(read(request)); r["revision"] = 4; write(request, r.dump()); });
    fixture();
    apply_staged_restore();
    assert(new_pair());
    check_copy();
    {
        const auto res = json::parse(read(g_backups / ("restore.result-" + stamp_now() + ".json")));
        assert(res["ok"] == true && res["worldFilesOmitted"] == true);
    }
    stage();
    apply_staged_restore();
    check_copy();  // a second restore in the same second must not overwrite the first safety pair
    assert(fs::exists(g_backups / ("_before-restore-" + stamp_now() + "-2") / save));
    fixture();
    write(cur, header(3, 2));
    const std::string other = "00000002-0000-0000-0000-000000000000";
    write(g_data_root / other / manifest, "other world");
    apply_staged_restore();
    assert(new_pair() && read(safety / save) == header(3, 2));
    assert(read(safety / "worlds" / other / manifest) == "other world");
    fixture();
    auto undated = header(2);
    undated[32] = 0;
    write(source / save, undated);
    index_backup();
    auto index = json::parse(read(index_file));
    index["worldUnix"] = 0;
    write(index_file, index.dump());
    stage();
    apply_staged_restore();
    if (read(cur) != undated || !fs::exists(live / shadow)) {
        std::cerr << "FAIL unrelated dated confirmation retired for restored staging\n";
        ++failed;
    }
    fixture();
    write(cur, "truncated");
    write(g_data_root / other / manifest, "unknown world");
    apply_staged_restore();
    if (!new_pair() || read(safety / save) != "truncated" || read(safety / "worlds" / other / manifest) != "unknown world") {
        std::cerr << "FAIL restore over a damaged live header\n";
        ++failed;
    }
    fixture();
    fs::remove(cur);
    fs::remove_all(live);
    apply_staged_restore();
    assert(new_pair());
    fixture();
    g_client = true;
    apply_staged_restore();
    assert(old_pair() && !fs::exists(request));
    g_client = false;
    interruptions();
    return failed ? 1 : 0;
}
