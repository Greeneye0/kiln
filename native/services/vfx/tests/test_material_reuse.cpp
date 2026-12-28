// SPDX-License-Identifier: MIT
// kiln-vfx's define_json takes a material the boot build already built (same mod, block, definition, and file bytes) from the boot's
// record instead of decoding its textures again (kvb::MaterialRecord, CookOptions::known_material). This test counts full builds and
// checks that every case reports exactly what a cook without records reports (today's define_json):
//   unchanged: 0 builds; an edited PNG, a missing PNG, a changed definition, a new definition: a full build each, same report.
// The same for a particle's texture and shader, which the boot build records by file (kvb::FileRecords): define_json's cook of an effect
// whose files are the same builds no texture and links no shader, with the report and the VFX of a cook without records.
// With a mod folder as argument it also times define_json's cook for every material of that mod, with and without the records:
//   native/services/vfx/tests/run_material_reuse.sh [mod folder with blocks/*.materials.json]
#include <unistd.h>

#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <set>
#include <thread>
#include <string>
#include <vector>

#include "../cook/vfxcook.h"

namespace fs = std::filesystem;
using kvb::ojson;

static int failures = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++failures;                                                          \
        }                                                                        \
    } while (0)

// ---- a PNG writer (stored deflate blocks): RGBA, w x h ----
static uint32_t crc32(const uint8_t* p, size_t n, uint32_t c = 0xffffffffu) {
    for (size_t i = 0; i < n; ++i) {
        c ^= p[i];
        for (int k = 0; k < 8; ++k) c = (c >> 1) ^ (0xedb88320u & (0u - (c & 1u)));
    }
    return c;
}
static void be32(std::vector<uint8_t>& v, uint32_t x) {
    for (int i = 3; i >= 0; --i) v.push_back(static_cast<uint8_t>(x >> (8 * i)));
}
static void chunk(std::vector<uint8_t>& out, const char* type, const std::vector<uint8_t>& data) {
    be32(out, static_cast<uint32_t>(data.size()));
    std::vector<uint8_t> td(type, type + 4);
    td.insert(td.end(), data.begin(), data.end());
    out.insert(out.end(), td.begin(), td.end());
    be32(out, crc32(td.data(), td.size()) ^ 0xffffffffu);
}
// `keep`: the channels that hold something (bit 0 is R), the others are 0.
static void write_png(const fs::path& file, uint32_t w, uint32_t h, uint8_t seed, uint32_t keep = 7) {
    std::vector<uint8_t> raw;
    for (uint32_t y = 0; y < h; ++y) {
        raw.push_back(0);
        for (uint32_t x = 0; x < w; ++x)
            for (int c = 0; c < 4; ++c) raw.push_back(c == 3 ? 255 : keep >> c & 1 ? static_cast<uint8_t>(x * 7 + y * 3 + c * 50 + seed) : 0);
    }
    std::vector<uint8_t> z = {0x78, 0x01};
    uint32_t a = 1, b = 0;
    for (uint8_t v : raw) a = (a + v) % 65521, b = (b + a) % 65521;
    for (size_t i = 0; i < raw.size(); i += 65535) {
        const size_t n = std::min<size_t>(65535, raw.size() - i);
        z.push_back(i + n == raw.size() ? 1 : 0);
        z.push_back(static_cast<uint8_t>(n));
        z.push_back(static_cast<uint8_t>(n >> 8));
        z.push_back(static_cast<uint8_t>(~n));
        z.push_back(static_cast<uint8_t>(~n >> 8));
        z.insert(z.end(), raw.begin() + static_cast<long>(i), raw.begin() + static_cast<long>(i + n));
    }
    be32(z, (b << 16) | a);
    std::vector<uint8_t> png = {0x89, 'P', 'N', 'G', 0x0d, 0x0a, 0x1a, 0x0a};
    std::vector<uint8_t> ihdr;
    be32(ihdr, w);
    be32(ihdr, h);
    ihdr.insert(ihdr.end(), {8, 6, 0, 0, 0});
    chunk(png, "IHDR", ihdr);
    chunk(png, "IDAT", z);
    chunk(png, "IEND", {});
    std::ofstream(file, std::ios::binary).write(reinterpret_cast<const char*>(png.data()), static_cast<std::streamsize>(png.size()));
}

// ---- the two cooks: kiln-vfx's boot build (records) and define_json's (one material, with or without the records) ----
struct Records {
    std::map<std::pair<std::string, std::string>, kvb::MaterialRecord> by_block;
};

static kvb::TextureCache memory_cache(std::map<std::string, kvb::Bytes>* store) {
    static std::mutex mu;  // the cook calls from several threads
    kvb::TextureCache c;
    c.get = [store](const std::string& k, kvb::Bytes* out) {
        std::lock_guard lk(mu);
        const auto it = store->find(k);
        if (it == store->end()) return false;
        *out = it->second;
        return true;
    };
    c.put = [store](const std::string& k, const kvb::Bytes& d) {
        std::lock_guard lk(mu);
        (*store)[k] = d;
    };
    return c;
}

static kvb::CookResult boot(const kvb::ModInput& mod, Records* recs, std::map<std::string, kvb::Bytes>* cache) {
    kvb::CookOptions opt;
    opt.cache = memory_cache(cache);
    opt.record_material = [recs](const kvb::MaterialRecord& r) { recs->by_block[{r.mod, r.name}] = r; };
    return kvb::cook_mods({mod}, opt);
}

// define_json's cook of one material block from code ({"format": 1, "materials": {name: definition}})
static kvb::CookResult define(const std::string& id, const std::string& dir, const std::string& name, const ojson& definition, const Records* recs,
                              std::map<std::string, kvb::Bytes>* cache) {
    kvb::ModInput m;
    m.id = id;
    m.dir = dir;
    m.side = "client";
    ojson only = ojson::object();
    only["format"] = 1;
    only["materials"] = ojson::object();
    only["materials"][name] = definition;
    m.documents.emplace_back("code", only.dump());
    kvb::CookOptions opt;
    opt.cache = memory_cache(cache);
    if (recs)
        opt.known_material = [recs, copy = kvb::MaterialRecord{}](const std::string& mod, const std::string& n, uint64_t def) mutable -> const kvb::MaterialRecord* {
            const auto it = recs->by_block.find({mod, n});
            if (it == recs->by_block.end() || it->second.definition != def) return nullptr;
            copy = it->second;
            return &copy;
        };
    return kvb::cook_mods({m}, opt);
}

static std::string report(const kvb::CookResult& r) { return kvb::report_json(r).dump(); }

// One define with the records and one without (today's): the same report, and the builds counted.
static void same_as_today(const char* what, const std::string& dir, const std::string& name, const ojson& def, const Records& recs,
                          std::map<std::string, kvb::Bytes>* cache, uint32_t want_built, uint32_t want_reused) {
    const kvb::CookResult with = define("test-mod", dir, name, def, &recs, cache);
    const kvb::CookResult today = define("test-mod", dir, name, def, nullptr, cache);
    const bool same = report(with) == report(today);
    const bool counted = with.materials_built == want_built && with.materials_reused == want_reused;
    std::printf("%-44s builds %u, reused %u, report %s today's (errors %zu)\n", what, with.materials_built, with.materials_reused,
                same ? "==" : "!=", with.errors.size());
    CHECK(same);
    CHECK(counted);
    CHECK(today.materials_built == (today.errors.empty() ? 1u : 0u) && today.materials_reused == 0);
}

// define_json's cook of one effect ({"format": 1, "vfx": {name: definition}}), with or without the boot build's file records
static kvb::CookResult define_vfx(const std::string& id, const std::string& dir, const std::string& name, const ojson& definition,
                                  const kvb::FileRecords* known, std::map<std::string, kvb::Bytes>* cache) {
    kvb::ModInput m;
    m.id = id;
    m.dir = dir;
    m.side = "client";
    ojson only = ojson::object();
    only["format"] = 1;
    only["vfx"] = ojson::object();
    only["vfx"][name] = definition;
    m.documents.emplace_back("code", only.dump());
    kvb::CookOptions opt;
    opt.cache = memory_cache(cache);
    opt.known_files = known;
    return kvb::cook_mods({m}, opt);
}

// what define_json hands on of a block: the report, each block's definition hash and the VFX resource
static std::string built_vfx(const kvb::CookResult& r) {
    std::string out = report(r);
    for (const kvb::BuiltBlock& b : r.blocks) out += std::to_string(b.definition);
    for (const kvb::ServedResource& s : r.resources)
        if (s.type == kvb::kTypeVfx) out.append(s.data.begin(), s.data.end());
    return out;
}

// One effect with the records and without (today's): the same, and the texture builds and shader links counted.
static void same_vfx(const char* what, const std::string& id, const std::string& dir, const std::string& name, const ojson& def,
                     const kvb::FileRecords& known, std::map<std::string, kvb::Bytes>* cache, uint32_t want_built, uint32_t want_linked) {
    const kvb::CookResult with = define_vfx(id, dir, name, def, &known, cache);
    const kvb::CookResult today = define_vfx(id, dir, name, def, nullptr, cache);
    const bool same = built_vfx(with) == built_vfx(today);
    std::printf("%-44s textures built %u (today %u), shaders linked %u (today %u), %s today's\n", what, with.textures_built,
                today.textures_built, with.shaders_linked, today.shaders_linked, same ? "==" : "!=");
    CHECK(same);
    CHECK(with.textures_built == want_built && with.shaders_linked == want_linked);
}

// A data file's effects, built at boot and then defined again one by one, as at a world's start.
static void vfx_files(const fs::path& dir) {
    const fs::path repo = fs::path(__FILE__).parent_path() / "../../../..";
    std::ifstream in(repo / "mods/samples/ShaderSample/shaders/build/swirl.spv", std::ios::binary);
    const std::string hooks((std::istreambuf_iterator<char>(in)), {});
    CHECK(!hooks.empty());
    fs::create_directories(dir / "fx");
    fs::create_directories(dir / "shaders");
    std::ofstream(dir / "shaders/hooks.spv", std::ios::binary) << hooks;
    write_png(dir / "fx/a.png", 64, 64, 1);
    write_png(dir / "fx/b.png", 32, 32, 2);
    const ojson v1 = kvb::parse_relaxed(R"({"particles": [{"burst": 1, "texture": "fx/a.png", "shader": "shaders/hooks.spv"}]})");
    const ojson v2 = kvb::parse_relaxed(R"({"particles": [{"burst": 4, "texture": "fx/a.png", "shader": "shaders/hooks.spv"}]})");
    const ojson v3 = kvb::parse_relaxed(R"({"particles": [{"burst": 2, "texture": "fx/b.png"}]})");
    ojson doc = ojson::object();
    doc["format"] = 1;
    doc["vfx"] = {{"v1", v1}, {"v2", v2}, {"v3", v3}};
    kvb::ModInput mod;
    mod.id = "test-mod";
    mod.dir = dir.string();
    mod.side = "client";
    mod.documents.emplace_back("blocks/fx.json", doc.dump(2));

    kvb::FileRecords records;
    std::map<std::string, kvb::Bytes> cache;
    kvb::CookOptions opt;
    opt.cache = memory_cache(&cache);
    opt.record_files = &records;
    const kvb::CookResult b = kvb::cook_mods({mod}, opt);
    CHECK(b.errors.empty() && b.warnings.empty() && b.blocks.size() == 3);
    CHECK(b.textures_built == 2 && b.shaders_linked == 1 && b.textures_reused == 0 && b.shaders_reused == 0);
    CHECK(records.by_key.size() == 3);

    same_vfx("an effect with a texture and a shader", "test-mod", dir.string(), "v1", v1, records, &cache, 0, 0);
    same_vfx("another that shares both", "test-mod", dir.string(), "v2", v2, records, &cache, 0, 0);
    same_vfx("one with a texture only", "test-mod", dir.string(), "v3", v3, records, &cache, 0, 0);
    ojson v1b = v1;
    v1b["particles"][0]["size"] = 3.0;
    same_vfx("a changed definition, the same files", "test-mod", dir.string(), "v1", v1b, records, &cache, 0, 0);
    // the texture's size comes from the record: the warning of a grid that doesn't divide it is still there
    const ojson grid = kvb::parse_relaxed(R"({"particles": [{"burst": 1, "texture": "fx/a.png", "flipbook": {"columns": 5, "rows": 3, "fps": 8}}]})");
    CHECK(define_vfx("test-mod", dir.string(), "grid", grid, &records, &cache).warnings.size() == 1);
    same_vfx("a flipbook that doesn't divide the texture", "test-mod", dir.string(), "grid", grid, records, &cache, 0, 0);
    // the same file as linear data is another texture
    const ojson linear = kvb::parse_relaxed(R"({"particles": [{"burst": 1, "texture": {"file": "fx/a.png", "linear": true}}]})");
    same_vfx("the same PNG as linear data", "test-mod", dir.string(), "linear", linear, records, &cache, 1, 0);
    // another mod's files are its own, also in one folder
    same_vfx("another mod", "other-mod", dir.string(), "v1", v1, records, &cache, 1, 1);
    // saved again with the same bytes: read again, taken
    const auto later = [&dir](const char* file, int seconds) {
        fs::last_write_time(dir / file, fs::last_write_time(dir / file) + std::chrono::seconds(seconds));
    };
    later("fx/a.png", 2);
    later("shaders/hooks.spv", 2);
    same_vfx("saved again, the same bytes", "test-mod", dir.string(), "v1", v1, records, &cache, 0, 0);
    // a shader that no longer passes: today's warning, and Kiln's sprite
    std::ofstream(dir / "shaders/hooks.spv", std::ios::binary) << hooks.substr(0, hooks.size() / 2);
    later("shaders/hooks.spv", 4);
    same_vfx("a shader changed after boot", "test-mod", dir.string(), "v1", v1, records, &cache, 0, 0);
    std::ofstream(dir / "shaders/hooks.spv", std::ios::binary) << hooks;
    // other pixels, the same size
    write_png(dir / "fx/a.png", 64, 64, 9);
    later("fx/a.png", 4);
    same_vfx("an edited PNG", "test-mod", dir.string(), "v1", v1, records, &cache, 1, 0);
    fs::remove(dir / "fx/b.png");
    same_vfx("a missing PNG", "test-mod", dir.string(), "v3", v3, records, &cache, 0, 0);

    // Other bytes with the old size and the old write time (an archive with fixed times unpacked over the folder). A definition from code
    // takes the record, which changes nothing: it serves nothing, and its report doesn't depend on the pixels. What the game draws comes
    // from a boot build, and that one reads every file, whatever the records say.
    ojson one = ojson::object();
    one["format"] = 1;
    one["vfx"] = {{"v1", v1}};
    mod.documents = {{"blocks/fx.json", one.dump(2)}};
    const kvb::CookResult first = kvb::cook_mods({mod}, opt);
    const auto size = fs::file_size(dir / "fx/a.png");
    const auto time = fs::last_write_time(dir / "fx/a.png");
    write_png(dir / "fx/a.png", 64, 64, 77);
    fs::last_write_time(dir / "fx/a.png", time);
    CHECK(fs::file_size(dir / "fx/a.png") == size && fs::last_write_time(dir / "fx/a.png") == time);
    const kvb::CookResult taken = define_vfx("test-mod", dir.string(), "v1", v1, &records, &cache);
    CHECK(taken.textures_reused == 1 && report(taken) == report(define_vfx("test-mod", dir.string(), "v1", v1, nullptr, &cache)));
    const kvb::CookResult next = kvb::cook_mods({mod}, opt);
    const auto texture = [](const kvb::CookResult& r) {  // names its pixels by their hash; the texture's id is made from mod and path
        for (const kvb::ServedResource& s : r.resources)
            if (s.type == kvb::kTypeTexture) return s.data;
        return kvb::Bytes{};
    };
    CHECK(next.textures_built == 1 && next.textures_reused == 0);
    CHECK(!texture(first).empty() && !texture(next).empty() && texture(next) != texture(first) && texture(taken).empty());
    same_vfx("after the next boot build", "test-mod", dir.string(), "v1", v1, records, &cache, 0, 0);
}

// tintMask in a pack that is loaded again: the same mask is taken from the record with its bits (the report lists them), and the field
// added, its PNG painted differently or the field taken away is a full build.
static void tint_masks(const fs::path& dir) {
    fs::create_directories(dir / "tint");
    write_png(dir / "tint/a.png", 32, 32, 1);
    write_png(dir / "tint/rb.png", 32, 32, 2, 5);
    write_png(dir / "tint/none.png", 16, 16, 2, 0);
    const ojson plain = kvb::parse_relaxed(R"({"albedo": "tint/a.png"})");
    const ojson body = kvb::parse_relaxed(R"({"albedo": "tint/a.png", "tintMask": "tint/rb.png"})");
    const ojson bare = kvb::parse_relaxed(R"({"albedo": "tint/a.png", "tintMask": "tint/none.png"})");
    ojson doc = ojson::object();
    doc["format"] = 1;
    doc["materials"] = {{"plain", plain}, {"body", body}, {"bare", bare}};
    kvb::ModInput mod;
    mod.id = "test-mod";
    mod.dir = dir.string();
    mod.side = "client";
    mod.documents.emplace_back("blocks/t.materials.json", doc.dump(2));
    Records recs;
    std::map<std::string, kvb::Bytes> cache;
    const kvb::CookResult b = boot(mod, &recs, &cache);
    CHECK(b.errors.empty() && b.materials_built == 3 && b.warnings.size() == 1);
    same_as_today("a tint mask, unchanged", dir.string(), "body", body, recs, &cache, 0, 1);
    same_as_today("a tint mask with nothing in it, unchanged", dir.string(), "bare", bare, recs, &cache, 0, 1);
    const kvb::CookResult taken = define("test-mod", dir.string(), "body", body, &recs, &cache);
    CHECK(taken.materials.size() == 1 && taken.materials[0].tint_bits == 5 && taken.materials[0].textures == 5);
    same_as_today("a tint mask added", dir.string(), "plain", body, recs, &cache, 1, 0);
    same_as_today("a tint mask taken away", dir.string(), "body", plain, recs, &cache, 1, 0);
    write_png(dir / "tint/rb.png", 32, 32, 2, 2);
    same_as_today("a tint mask painted differently", dir.string(), "body", body, recs, &cache, 1, 0);
    CHECK(define("test-mod", dir.string(), "body", body, &recs, &cache).materials[0].tint_bits == 2);
}

// The same for hair: the fields that are only flags, the direction of the shine and the height map.
static void hair(const fs::path& dir) {
    fs::create_directories(dir / "hair");
    write_png(dir / "hair/a.png", 32, 32, 1);
    write_png(dir / "hair/d.png", 32, 32, 2);
    const ojson plain = kvb::parse_relaxed(R"({"kind": "dithered", "albedo": "hair/a.png"})");
    const ojson strand = kvb::parse_relaxed(R"({"kind": "dithered", "albedo": "hair/a.png", "gradient": true, "height": "hair/d.png", "anisotropy": "hair/d.png"})");
    ojson turned = strand;
    turned["anisotropy"] = kvb::parse_relaxed(R"({"map": "hair/d.png", "rotation": 90})");
    ojson flagged = plain;
    flagged["gradient"] = true;
    ojson doc = ojson::object();
    doc["format"] = 1;
    doc["materials"] = {{"plain", plain}, {"strand", strand}};
    kvb::ModInput mod;
    mod.id = "test-mod";
    mod.dir = dir.string();
    mod.side = "client";
    mod.documents.emplace_back("blocks/t.materials.json", doc.dump(2));
    Records recs;
    std::map<std::string, kvb::Bytes> cache;
    const kvb::CookResult b = boot(mod, &recs, &cache);
    CHECK(b.errors.empty() && b.materials_built == 2 && b.warnings.empty());
    same_as_today("hair, unchanged", dir.string(), "strand", strand, recs, &cache, 0, 1);
    same_as_today("the gradient added", dir.string(), "plain", flagged, recs, &cache, 1, 0);
    same_as_today("the direction turned", dir.string(), "strand", turned, recs, &cache, 1, 0);
    same_as_today("hair taken away", dir.string(), "strand", plain, recs, &cache, 1, 0);
    write_png(dir / "hair/d.png", 32, 32, 3);
    same_as_today("the direction painted differently", dir.string(), "strand", strand, recs, &cache, 1, 0);
}

static int timed(const fs::path& modDir) {
    // every blocks/*.materials.json of the mod: the boot build of them all, then define_json's cook of each block on its own
    kvb::ModInput mod;
    mod.id = "kiln-equipment";
    mod.dir = modDir.string();
    mod.side = "client";
    std::vector<std::pair<std::string, ojson>> blocks;
    for (const auto& e : fs::directory_iterator(modDir / "blocks")) {
        const std::string n = e.path().filename().string();
        if (n.size() < 15 || n.substr(n.size() - 15) != ".materials.json") continue;
        std::ifstream f(e.path(), std::ios::binary);
        const std::string text((std::istreambuf_iterator<char>(f)), {});
        mod.documents.emplace_back("blocks/" + n, text);
        const ojson doc = kvb::parse_relaxed(text);
        for (auto it = doc["materials"].begin(); it != doc["materials"].end(); ++it) blocks.emplace_back(it.key(), it.value());
    }
    Records recs;
    std::map<std::string, kvb::Bytes> cache;
    const auto t0 = std::chrono::steady_clock::now();
    const kvb::CookResult b = boot(mod, &recs, &cache);
    const auto t1 = std::chrono::steady_clock::now();
    double with_ms = 0, today_ms = 0;
    uint32_t built = 0, reused = 0, differ = 0;
    for (const auto& [name, def] : blocks) {
        const auto a = std::chrono::steady_clock::now();
        const kvb::CookResult r1 = define(mod.id, mod.dir, name, def, &recs, &cache);
        const auto m = std::chrono::steady_clock::now();
        const kvb::CookResult r2 = define(mod.id, mod.dir, name, def, nullptr, &cache);
        const auto z = std::chrono::steady_clock::now();
        with_ms += std::chrono::duration<double, std::milli>(m - a).count();
        today_ms += std::chrono::duration<double, std::milli>(z - m).count();
        built += r1.materials_built;
        reused += r1.materials_reused;
        if (report(r1) != report(r2)) ++differ;
    }
    std::printf("%s: boot build of %zu materials (%u built, %zu records) %.0f ms (textures encoded, cache cold)\n", mod.id.c_str(), blocks.size(),
                b.materials_built, recs.by_block.size(), std::chrono::duration<double, std::milli>(t1 - t0).count());
    std::printf("define_json's cook of each of the %zu materials, the texture cache warm: today %.0f ms (%.1f ms each), with the boot's records %.0f ms "
                "(%.1f ms each): %u built, %u reused, %u report(s) differ\n",
                blocks.size(), today_ms, today_ms / static_cast<double>(blocks.size()), with_ms, with_ms / static_cast<double>(blocks.size()), built, reused,
                differ);
    CHECK(differ == 0 && built == 0 && reused == blocks.size());
    return failures ? 1 : 0;
}

int main(int argc, char** argv) {
    std::setvbuf(stdout, nullptr, _IOLBF, 0);
    if (argc > 1) return timed(argv[1]);

    const char* tmp = std::getenv("TMPDIR");
    const fs::path dir = fs::path(tmp && *tmp ? tmp : "/tmp") / ("kiln-material-reuse-" + std::to_string(getpid()));
    fs::create_directories(dir / "tex");
    write_png(dir / "tex/a.png", 64, 64, 1);
    write_png(dir / "tex/b.png", 32, 32, 2);
    write_png(dir / "tex/c.png", 64, 64, 3);
    const ojson m1 = kvb::parse_relaxed(R"({"albedo": "tex/a.png", "roughness": 0.5})");
    const ojson m2 = kvb::parse_relaxed(R"({"albedo": "tex/b.png", "normal": {"map": "tex/a.png", "strength": 2}, "metallic": 1})");
    const ojson m3 = kvb::parse_relaxed(R"({"tint": "#336699"})");
    const ojson m5 = kvb::parse_relaxed(R"({"albedo": "tex/c.png"})");
    ojson doc = ojson::object();
    doc["format"] = 1;
    doc["materials"] = ojson::object();
    doc["materials"]["m1"] = m1;
    doc["materials"]["m2"] = m2;
    doc["materials"]["m3"] = m3;
    doc["materials"]["m5"] = m5;
    kvb::ModInput mod;
    mod.id = "test-mod";
    mod.dir = dir.string();
    mod.side = "client";
    mod.documents.emplace_back("blocks/m.materials.json", doc.dump(2));

    Records recs;
    std::map<std::string, kvb::Bytes> cache;
    const kvb::CookResult b = boot(mod, &recs, &cache);
    CHECK(b.errors.empty() && b.materials_built == 4 && b.materials_reused == 0 && recs.by_block.size() == 4);
    const auto key = [](const char* n) { return std::make_pair(std::string("test-mod"), std::string(n)); };
    CHECK((recs.by_block[key("m2")].files.size() == 2 && recs.by_block[key("m3")].files.empty()));

    {
        auto skin = mod;
        const auto def = kvb::parse_relaxed(R"({"edits":"39745562-5d58-4749-bc64-582e5630324a","subsurface":{"mask":"tex/a.png"}})");
        skin.documents = {{"skin", ojson{{"materials", {{"skin", def}}}}.dump()}};
        Records records;
        auto result = boot(skin, &records, &cache);
        CHECK(result.materials_built == 1 && records.by_block[key("skin")].subsurface);
        same_as_today("unchanged edit (one mask)", dir.string(), "skin", def, records, &cache, 0, 1);
    }
    same_as_today("unchanged (a file)", dir.string(), "m1", m1, recs, &cache, 0, 1);
    same_as_today("unchanged (two files, one shared)", dir.string(), "m2", m2, recs, &cache, 0, 1);
    same_as_today("unchanged (no file)", dir.string(), "m3", m3, recs, &cache, 0, 1);
    same_as_today("the same again (a second world)", dir.string(), "m1", m1, recs, &cache, 0, 1);
    {
        // a pack defines hundreds of these one by one while it loads: a block the boot build made starts no thread
        std::mutex mu;
        std::set<std::thread::id> on;
        kvb::CookOptions opt;
        opt.threads = 8;
        opt.cache = memory_cache(&cache);
        opt.read_file = [&](const std::string& path, kvb::Bytes* out, std::string* why) {
            std::lock_guard lk(mu);
            on.insert(std::this_thread::get_id());
            std::ifstream f(path, std::ios::binary);
            out->assign(std::istreambuf_iterator<char>(f), {});
            return f.good() || f.eof() || (*why = "can't read it", false);
        };
        opt.known_material = [&recs](const std::string& m, const std::string& n, uint64_t) -> const kvb::MaterialRecord* {
            const auto it = recs.by_block.find({m, n});
            return it == recs.by_block.end() ? nullptr : &it->second;
        };
        kvb::ModInput one = mod;
        ojson only = ojson::object();
        only["format"] = 1;
        only["materials"] = ojson::object();
        only["materials"]["m1"] = m1;
        one.documents = {{"code", only.dump()}};
        CHECK(kvb::cook_mods({one}, opt).materials_reused == 1);
        CHECK(on.size() == 1 && on.count(std::this_thread::get_id()));
    }
    // a definition changed in code: its hash differs
    ojson m1b = m1;
    m1b["roughness"] = 0.25;
    same_as_today("a changed definition", dir.string(), "m1", m1b, recs, &cache, 1, 0);
    // a block the boot build never saw
    same_as_today("a new definition", dir.string(), "m4", kvb::parse_relaxed(R"({"albedo": "tex/b.png"})"), recs, &cache, 1, 0);
    // a reloaded pack from another folder with the same bytes: the same build, so the record is good
    fs::create_directories(dir / "copy/tex");
    fs::copy_file(dir / "tex/a.png", dir / "copy/tex/a.png");
    same_as_today("the same bytes in another folder", (dir / "copy").string(), "m1", m1, recs, &cache, 0, 1);
    // a PNG edited after boot (same size, other pixels)
    write_png(dir / "tex/a.png", 64, 64, 9);
    same_as_today("an edited PNG", dir.string(), "m1", m1, recs, &cache, 1, 0);
    same_as_today("an edited PNG another block shares", dir.string(), "m2", m2, recs, &cache, 1, 0);
    // a PNG gone after boot: today's error, the same
    fs::remove(dir / "tex/c.png");
    same_as_today("a missing PNG", dir.string(), "m5", m5, recs, &cache, 0, 0);
    // a PNG turned into something that is not a PNG: today's error
    std::ofstream(dir / "tex/b.png", std::ios::binary) << "not a png";
    same_as_today("a PNG that no longer decodes", dir.string(), "m4", kvb::parse_relaxed(R"({"albedo": "tex/b.png"})"), recs, &cache, 0, 0);

    vfx_files(dir);
    tint_masks(dir);
    hair(dir);

    fs::remove_all(dir);
    if (failures) {
        std::fprintf(stderr, "%d check(s) failed\n", failures);
        return 1;
    }
    std::printf("test_material_reuse: all checks passed\n");
    return 0;
}
