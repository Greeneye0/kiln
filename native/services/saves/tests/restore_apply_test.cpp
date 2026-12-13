// SPDX-License-Identifier: MIT
#include "../world_save_identity.h"
#include "../restore_inventory.h"
#include <nlohmann/json.hpp>
#include <cassert>
#include <iostream>

namespace fs = std::filesystem;
using json = nlohmann::json;
using Header = kiln::saves::WorldFileHeader;
const fs::path root = fs::absolute("fixture"), g_backups = root / "backups", g_save_dir = root / "saves",
               g_data_root = root / "data";
bool g_client = false;
std::string stamp_now() { return "20261213-100000"; }
std::string u8s(const fs::path& p) { return p.string(); }
fs::path u8p(const std::string& s) { return s; }
#define logf(...) ((void)0)
constexpr auto MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_WRITE_THROUGH = 8;
int GetLastError() { return 0; }
bool MoveFileExW(const char* from, const char* to, int) { fs::rename(from, to); return true; }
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
    write(source / side / character, "new character");
    write(root / "body", body);
    auto sha = ksaves::file_sha256(root / "body");
    blob = "blobs/" + sha.substr(0, 2) + "/" + sha + ".json";
    write(live / blob, std::string(body.size(), 'x'));
    write(source / side / blob, body);
    write(source / side / manifest, json{{"format", 1}, {"state", "pending"}, {"world", world}, {"revision", 2},
          {"bundles", {{"world/test", {{"sha256", sha}, {"size", body.size()}}}}}}.dump());
    index_backup();
}
bool old_pair() {
    return read(cur) == header(3) && read(live / shadow) == "old exact" && read(live / manifest) == "old pending" &&
           read(live / character) == "old character" && read(live / blob) == std::string(body.size(), 'x');
}
bool new_pair() {
    return read(cur) == header(2) && !fs::exists(live / shadow) && read(live / manifest) == read(source / side / manifest) &&
           read(live / character) == "new character" && read(live / blob) == body;
}
int main() {
    int failed = 0;
    auto reject = [&](const char* why, auto damage) {
        fixture();
        damage();
        apply_staged_restore();
        if (!old_pair()) { std::cerr << "FAIL " << why << '\n'; ++failed; }
    };
    reject("world beyond header", [] { write(source / save, header(2) + "damage"); });
    reject("missing manifest", [] { fs::remove(source / side / manifest); });
    reject("same size corruption", [] { write(source / side / blob, std::string(body.size(), 'z')); });
    reject("reindexed corrupt blob", [] { write(source / side / blob, "{}"); index_backup(); });
    reject("changed index", [] { write(index_file, read(index_file) + " "); });
    reject("bad time", [] { auto bytes = header(2); bytes[32] = 9; write(source / save, bytes); index_backup(); });
    reject("partial manifest", [] { write(source / side / manifest, "{}"); index_backup(); });
    reject("unindexed", [] { write(source / side / "extra", "unindexed"); });
    reject("indexed extra", [] { write(source / side / "extra", "indexed"); index_backup(); });
    reject("character", [] { fs::remove(source / side / character); });
    reject("different request", [] { auto r = json::parse(read(request)); r["revision"] = 4; write(request, r.dump()); });
    fixture();
    apply_staged_restore();
    assert(read(cur) == header(2));
    return failed ? 1 : 0;
}
