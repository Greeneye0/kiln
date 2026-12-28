// SPDX-License-Identifier: MIT
#include "kiln_mod_files.hpp"
#include "../src/server_cook_scan.h"
#include <cassert>
#include <chrono>
#include <iostream>

int main(int argc, char** argv) {
    assert(argc == 2);
    const std::filesystem::path state = argv[1];
    std::filesystem::create_directories(state);
    const auto file = state / "mod-files-42.json";
    const auto modpack = state / "pack.kilnpack";
    std::ofstream(modpack) << "not a mod";
    assert(!kiln::mod_files::has_packages({}, state, true));
    const auto package = state / "mod.KILN";
    std::ofstream(package) << "preflight validates these bytes";
    assert(kiln::mod_files::has_packages({}, state, true));
    assert(!kiln::mod_files::has_packages({}, state, false));
    assert(kiln::mod_files::has_packages({package}, state, false));
    assert(kiln::mod_files::package_path(state / ".kiln")); // matches Path.GetExtension in the host
    std::filesystem::remove(package);
    std::filesystem::create_directory(state / "folder.kiln");
    assert(!kiln::mod_files::has_packages({}, state, true));

    std::vector<std::filesystem::path> dirs{"unchanged"};
    assert(!kiln::mod_files::read(state, dirs, 42));
    auto write = [&](const nlohmann::json& j) { std::ofstream(file) << j.dump(); };
    write({{"format", 1}, {"pid", 41}, {"mods", nlohmann::json::array()}});
    assert(!kiln::mod_files::read(state, dirs, 42));
    assert(dirs.size() == 1 && dirs[0] == "unchanged");
    write({{"format", 1}, {"pid", 42}, {"mods", {{{"directory", "/data/mod/.kiln-content/hash"}, {"source", "/mods/mod.kiln"}},
                                             {{"directory", "/mods/development"}, {"source", "/mods/development"}}}}});
    std::vector<std::filesystem::path> packages;
    assert(kiln::mod_files::read(state, dirs, 42, &packages));
    assert(packages.size() == 1 && packages[0] == "/data/mod/.kiln-content/hash");
    assert(kiln::mod_files::package_content(nullptr, packages[0]));
    assert(!kiln::mod_files::package_content(nullptr, "/mods/development"));
    assert(dirs.size() == 2 && dirs[0] == "/data/mod/.kiln-content/hash" && dirs[1] == "/mods/development");
    write({{"format", 1}, {"pid", 42}, {"mods", {{{"directory", "/mods/folder.kiln"}, {"source", "/mods/folder.kiln"}}}}});
    assert(kiln::mod_files::read(state, dirs, 42, &packages) && packages.empty());
    assert(!kiln::mod_files::package_content(nullptr, "/mods/folder.kiln"));
    assert(kiln::mod_files::package_content(nullptr, "/data/mod/.kiln-content/hash"));
    write({{"format", 1}, {"pid", 42}, {"mods", nlohmann::json::array()}});
    assert(kiln::mod_files::read(state, dirs, 42) && dirs.empty());
    write({{"format", 1}, {"pid", 42}, {"mods", {{{"directory", 12}}}}});
    assert(!kiln::mod_files::read(state, dirs, 42));
    assert(kiln::mod_files::package_content(nullptr, "/data/mod/.kiln-content/hash"));
    write({{"format", 1}, {"pid", 42}, {"mods", {{{"directory", "/data/mod/.kiln-content/unknown"}}}}});
    assert(!kiln::mod_files::read(state, dirs, 42)); // never publish an unclassified directory
    const auto cache = state / ".kiln-content", hash = cache / "hash";
    std::filesystem::create_directories(hash);
    std::ofstream(hash / "plain") << "test";
    assert(kiln::mod_files::plain_package_path(hash, hash / "plain"));
    std::filesystem::create_symlink(hash / "plain", hash / "link");
    assert(!kiln::mod_files::plain_package_path(hash, hash / "link"));
    std::filesystem::rename(cache, state / "elsewhere");
    std::filesystem::create_directory_symlink(state / "elsewhere", cache);
    assert(!kiln::mod_files::plain_package_path(hash, hash / "plain"));
    namespace fs = std::filesystem;
    const auto cook = state / "cook";
    assert(!kiln::clr::server_python_leftover(cook));
    fs::create_directories(cook / ".python-mine");
    std::ofstream(cook / "python.zip") << "zip";
    assert(!kiln::clr::server_python_leftover(cook));
    for (const auto* prefix : {".python-", ".unpack-"}) {
        const auto leftover = cook / (prefix + std::string(32, 'a'));
        fs::create_directory(leftover);
        assert(kiln::clr::server_python_leftover(cook));
        fs::remove(leftover);
    }
    const auto mods = state / "mods";
    for (int i = 0; i < 50; ++i) {
        const auto p = mods / std::to_string(i);
        fs::create_directories(p / "assets");
        fs::create_directories(p / "blocks");
        std::ofstream(p / "kiln.mod.json") << "{}";
        std::ofstream(p / "blocks/items.json") << R"({"format":1,"items":{"flower":{}}})";
    }
    const auto before = std::chrono::steady_clock::now();
    for (int i = 0; i < 50; ++i) assert(!kiln::clr::dir_may_need_server_cook(mods / std::to_string(i)));
    const auto elapsed = std::chrono::steady_clock::now() - before;
    std::cout << "server cook check for 50 ordinary mods with blocks: "
              << std::chrono::duration<double, std::milli>(elapsed).count() << " ms\n";
    std::ofstream(mods / "0/blocks/items.json") << R"({"anim\u0061tions":{"walk":{"clips":"a.glb"}}})";
    assert(kiln::clr::dir_may_need_server_cook(mods / "0"));
    std::ofstream(mods / "1/assets/cook.json") << "{}";
    assert(kiln::clr::dir_may_need_server_cook(mods / "1"));
    std::filesystem::remove_all(state);
    std::cout << "mod file index and preflight selection: 81 checks passed\n";
}
