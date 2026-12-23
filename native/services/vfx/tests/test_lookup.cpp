// SPDX-License-Identifier: MIT
// What a definition from code reads of its mod's other files (lookup.h): nothing when no particle names a material, the data files
// once until one of them changes, and of the pending files the named ones.
#include <chrono>
#include <cstdio>
#include <fstream>
#include <iterator>
#include <mutex>
#include <stdexcept>

#include "nlohmann/json.hpp"

#include "../lookup.h"
#include "../pending.h"

namespace {
using J = nlohmann::ordered_json;
namespace fs = std::filesystem;
using Names = std::set<std::string>;
int failures = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    failures += !ok;
}
void put(const fs::path& p, const std::string& text) {
    fs::create_directories(p.parent_path());
    std::ofstream(p, std::ios::binary) << text;
}

// cook_code's own lookup (run_lookup.sh cuts it out of boot.cpp), with the folder reader and the cook around it replaced.
namespace kvb {
struct ModInput {
    std::string id, dir;
    std::vector<std::pair<std::string, std::string>> documents;
    std::vector<std::string> lookup_documents;
};
using CookResult = ModInput;
J parse_relaxed(const std::string& text) { return J::parse(text, nullptr, false, true); }
}  // namespace kvb
#define KILN_PATH_DATA 0
fs::path g_data;
int g_folder_reads = 0, g_pending_reads = 0;
fs::path to_path(const std::string& s) { return s; }
std::string api_path(int) { return g_data.string(); }
std::string text_of(const fs::path& p) {
    std::ifstream f(p, std::ios::binary);
    return {std::istreambuf_iterator<char>(f), {}};
}
void add_pending(const fs::path& root, kvb::ModInput* m, kvx_pending::Budget& budget, const std::vector<std::string>* only = nullptr) {
    auto files = kvx_pending::read(
        root, root / m->id, budget,
        [](const fs::path& p, size_t, std::string* text, std::string*) {
            ++g_pending_reads;
            *text = text_of(p);
            return true;
        },
        [](const fs::path&, const std::string&) {}, only);
    for (auto& [name, text] : files) m->documents.emplace_back("pending/" + name, std::move(text));
}
bool read_mod(const std::string& dir, const fs::path& pending_root, kvb::ModInput* m) {
    ++g_folder_reads;
    m->id = "fx";
    for (const char* folder : {"blocks", "blocks/generated"})
        if (fs::path at = fs::path(dir) / folder; fs::is_directory(at))
            for (const auto& e : fs::directory_iterator(at))
                if (e.path().extension() == ".json") m->documents.emplace_back(e.path().string(), text_of(e.path()));
    kvx_pending::Budget budget;
    if (!pending_root.empty()) add_pending(pending_root, m, budget);
    return !m->documents.empty();
}
#include "lookup_glue.inc"
std::vector<std::string> looked_up(const std::string& dir, const char* document) {
    kvb::ModInput m;
    m.id = "fx";
    m.dir = dir;
#ifdef OLD_LOOKUP
    return cook_code(m, J::parse(document).contains("vfx")).lookup_documents;
#else
    return cook_code(m, kvx_lookup::named(J::parse(document))).lookup_documents;
#endif
}

void test_definitions(const fs::path& base) {
    fs::remove_all(base);
    const fs::path mod = base / "mods" / "fx";
    g_data = base / "data";
    const fs::path pending = g_data / "vfx" / "pending" / "fx";
    put(mod / "blocks" / "a.json", R"({"vfx":{"a":{}},"materials":{"ice":{"albedo":"data.png"}}})");
    for (int i = 0; i < 300; ++i) put(pending / ("e" + std::to_string(i) + ".json"), R"({"format":1,"vfx":{"e":{}}})");
    put(pending / "material-ice.json", R"({"format":1,"materials":{"ice":{"albedo":"kept.png"}}})");
    put(pending / "material-steel.json", R"({"format":1,"materials":{"steel":{}}})");
    const char* plain = R"({"vfx":{"a":{"particles":[{"burst":2}]}}})";
    for (int i = 0; i < 50; ++i) looked_up(mod.string(), plain);
    check(g_folder_reads == 0 && g_pending_reads == 0 && looked_up(mod.string(), plain).empty(), "a definition that names no material reads no file of its mod");
    const char* iced = R"({"vfx":{"a":{"particles":[{"material":"ice"}]}}})";
    for (int i = 0; i < 50; ++i) looked_up(mod.string(), iced);
    check(g_folder_reads == 1 && g_pending_reads == 50, "one that names a material opens that pending file, and the data files once for all of them");
    const auto found = looked_up(mod.string(), iced);
    check(found.size() == 2 && found[0].find("data.png") != std::string::npos && found[1].find("kept.png") != std::string::npos,
          "the mod's data file comes before the material kept from code");
    const auto steel = looked_up(mod.string(), R"({"vfx":{"a":{"particles":[{"material":"steel"}]}}})");
    check(steel.size() == 2 && steel[1].find("steel") != std::string::npos, "a material kept from code alone is found");
    put(mod / "blocks" / "a.json", R"({"materials":{"ice":{"albedo":"changed.png"}}})");
    check(looked_up(mod.string(), iced)[0].find("changed.png") != std::string::npos, "a material changed in the data file is the one looked up");
}
}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) return 2;
#ifdef OLD_LOOKUP
    test_definitions(fs::path(argv[1]) / "definitions");
    std::printf("%d failures\n", failures);
    return failures ? 1 : 0;
#endif
    using namespace kvx_lookup;
    check(named(J::parse(R"({"vfx":{"a":{"particles":[{"burst":2,"color":"#fff"}],"light":{"radius":3}}}})")).empty(), "no particle names a material");
    check(named(J::parse(R"({"vfx":{"a":{"particles":[{"material":"steel"},{"material":"ice"},{"material":"steel"}]}}})")) == Names{"ice", "steel"},
          "the materials of every particle, each once");
    check(named(J::parse(R"({"vfx":{"a":{"particles":[{"material":"steel"},{"material":"ice"}]}},"materials":{"ice":{}}})")) == Names{"steel"},
          "a material the document defines is not looked up");
    check(named(J::parse(R"({"materials":{"ice":{"material":"x"}}})")).empty() && named(J::parse("[]")).empty() &&
              named(J::parse(R"({"vfx":{"a":{"particles":[{"material":4}]}}})")).empty(),
          "materials alone, another shape and a material that is no name look nothing up");

    check(materials_of(J::parse(R"({"format":1,"vfx":{"a":{}},"items":{"b":{}},"materials":{"ice":{"albedo":"i.png"}}})")) ==
              R"({"materials":{"ice":{"albedo":"i.png"}}})",
          "only a document's materials are kept");
    check(materials_of(J::parse(R"({"vfx":{"a":{}}})")).empty() && materials_of(J::parse(R"({"materials":{}})")).empty() &&
              materials_of(J::parse(R"({"materials":[1]})")).empty() && materials_of(J()).empty(),
          "a document without materials is not kept");

    check(pending_file("ice.1") == "material-ice.1.json", "a pending material's file");
    check(!pending_file("") && !pending_file("a/../../b") && !pending_file("a\\b") && !pending_file("a:b") && !pending_file("a\nb"),
          "a name that leads elsewhere has no file");

    const fs::path base = argv[1];
    fs::remove_all(base);
    const fs::path a = base / "a", b = base / "b";
    const std::vector<fs::path> of_a{a / "blocks", a / "blocks" / "generated"}, of_b{b / "blocks", b / "blocks" / "generated"};
    put(a / "blocks" / "a.json", "one");
    put(a / "blocks" / "notes.txt", "x");
    put(b / "blocks" / "a.json", "two");
    int reads = 0;
    const auto read = [&](const std::string& dir) {
        ++reads;
        return std::vector<std::string>{dir + std::to_string(reads)};
    };
    Files files;
    const std::string da = a.string(), db = b.string();
    for (int i = 0; i < 2485; ++i) files.of(da, of_a, read);
    check(reads == 1 && files.of(da, of_a, read) == std::vector<std::string>{da + "1"}, "2,485 definitions of one mod read its data files once");
    put(a / "blocks" / "notes.txt", "longer");
    files.of(da, of_a, read);
    check(reads == 1, "a file that is no JSON changes nothing");
    put(a / "blocks" / "a.json", "three");
    check(files.of(da, of_a, read) == std::vector<std::string>{da + "2"}, "a data file of another size is read again");
    fs::last_write_time(a / "blocks" / "a.json", fs::last_write_time(a / "blocks" / "a.json") + std::chrono::seconds(2));
    files.of(da, of_a, read);
    check(reads == 3, "a data file written again with the same size is read again");
    put(a / "blocks" / "generated" / "a.json", "baked");
    files.of(da, of_a, read);
    check(reads == 4, "a new baked file is read");
    fs::remove(a / "blocks" / "a.json");
    files.of(da, of_a, read);
    check(reads == 5, "a removed file is noticed");
    check(files.of(db, of_b, read) == std::vector<std::string>{db + "6"} && files.of(da, of_a, read) == std::vector<std::string>{da + "7"},
          "another mod's files are its own");
    bool threw = false;
    try {
        files.of(db, of_b, [](const std::string&) -> std::vector<std::string> { throw std::runtime_error("x"); });
    } catch (const std::runtime_error&) {
        threw = true;
    }
    files.of(da, of_a, read);
    check(threw && reads == 8, "a read that failed keeps nothing");
    test_definitions(base / "definitions");
    std::printf("%d failures\n", failures);
    return failures ? 1 : 0;
}
