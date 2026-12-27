// SPDX-License-Identifier: MIT
// save_budget.h: reading a written world container, when its size is said, and when the game's retries come back.
#include "../save_budget.h"

#include <cstdio>
#include <string>
#include <system_error>

using namespace ksaves;

static int failures = 0;
#define CHECK(x)                                                   \
    do {                                                           \
        if (!(x)) {                                                \
            std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #x); \
            ++failures;                                            \
        }                                                          \
    } while (0)

static void put(std::vector<uint8_t>& d, size_t at, uint32_t v) { std::memcpy(&d[at], &v, 4); }

struct Blob { std::string name; uint32_t bytes; };

// A container as the game writes it: a 0x30-byte header, the blobs, then from the next multiple of 16 the directory (20
// bytes a blob, names). Its offset in the header counts from that field, so it is 40 less than where the entries begin.
static std::vector<uint8_t> container(const std::vector<Blob>& blobs) {
    std::vector<uint8_t> d(0x30, 0);
    std::memcpy(d.data(), "SV2C", 4);
    std::vector<uint32_t> offsets;
    for (const Blob& b : blobs) {
        offsets.push_back(static_cast<uint32_t>(d.size()));
        d.resize(d.size() + b.bytes, 0x5a);
    }
    d.resize((d.size() + 15) / 16 * 16, 0);
    const size_t at = d.size() - 40, count = blobs.size();
    d.resize(at + 40 + 20 * count, 0);
    for (size_t i = 0; i < count; ++i) {
        const size_t e = at + 40 + 20 * i;
        put(d, e, static_cast<uint32_t>(d.size() - e));
        put(d, e + 4, static_cast<uint32_t>(blobs[i].name.size()));
        put(d, e + 8, offsets[i]);
        put(d, e + 12, blobs[i].bytes);
        d.insert(d.end(), blobs[i].name.begin(), blobs[i].name.end());
    }
    put(d, 0x08, static_cast<uint32_t>(d.size()));
    put(d, 0x28, static_cast<uint32_t>(at));
    put(d, 0x2C, static_cast<uint32_t>(count));
    return d;
}

static std::filesystem::path g_file;
static bool parses(const std::vector<uint8_t>& d, WorldSize* out) {
    std::ofstream(g_file, std::ios::binary | std::ios::trunc)
        .write(reinterpret_cast<const char*>(d.data()), static_cast<std::streamsize>(d.size()));
    return read_world_size(g_file, out);
}

int main() {
    g_file = std::filesystem::temp_directory_path() / "kiln-save-budget-test.ksd";
    const auto good = container({{"base00", 1000}, {"entity_chunk00", 70}, {"base01", 500}, {"basement", 9}, {"base", 3},
                                 {"base132", 20}});
    WorldSize w;
    CHECK(parses(good, &w));
    CHECK(w.bytes == good.size());
    CHECK(w.records == 3 && w.record_bytes == 1520);  // "basement" and "base" are not base records
    CHECK(parses(container({}), &w) && w.records == 0 && w.record_bytes == 0);
    // the names and sizes of a real server's world (2026-12-25) give that file's length and directory offset
    const auto real = container({{"world_metadata", 133}, {"base00", 20601}, {"entity_chunk00", 273}, {"snapping", 41},
                                 {"miscellaneous", 51}, {"world_knowledge", 57}, {"weather", 1250}, {"logic", 34},
                                 {"chunk_persistent_data", 40907}});
    uint32_t real_at = 0;
    std::memcpy(&real_at, &real[0x28], 4);
    CHECK(real.size() == 63691 && real_at == 63368);
    CHECK(parses(real, &w) && w.records == 1 && w.record_bytes == 20601);

    const size_t at = (0x30 + 1000 + 70 + 500 + 9 + 3 + 20 + 15) / 16 * 16 - 40;
    const size_t last = 0x30 + 1000 + 70 + 500 + 9 + 3, last_bytes = at + 40 + 20 * 5 + 12;
    CHECK(last + 20 > at);  // the last blob reaches past the header's number, as in every real file
    auto full = good;
    put(full, last_bytes, static_cast<uint32_t>(at + 40 - last));
    CHECK(parses(full, &w));  // up to the first entry
    const auto refused = [&](auto change) {
        auto bad = good;
        change(bad);
        WorldSize out{7, 7, 7};
        const bool ok = parses(bad, &out);
        return !ok && out.bytes == 7 && out.records == 7;  // nothing is written for a file it does not know
    };
    CHECK(refused([](auto& d) { d[0] = 'X'; }));
    CHECK(refused([](auto& d) { d.pop_back(); }));                      // the header's size no longer matches
    CHECK(refused([](auto& d) { put(d, 0x28, 0xfffffff0u); }));          // directory past the end
    CHECK(refused([](auto& d) { put(d, 0x28, 4); }));                    // directory inside the header
    CHECK(refused([](auto& d) { put(d, 0x2C, 0x10000000u); }));          // more blobs than the directory holds
    CHECK(refused([&](auto& d) { put(d, at + 40, 0xfffffff0u); }));      // name out of the file
    CHECK(refused([&](auto& d) { put(d, at + 40 + 4, 0xfffffff0u); }));  // name longer than the file
    CHECK(refused([&](auto& d) { put(d, at + 40 + 8, static_cast<uint32_t>(at) + 1); }));  // blob behind the directory
    CHECK(refused([&](auto& d) { put(d, at + 40 + 12, 0xfffffff0u); }));
    CHECK(refused([&](auto& d) { put(d, last_bytes, static_cast<uint32_t>(at + 40 - last) + 1); }));  // into the entries
    CHECK(refused([](auto& d) { d.resize(0x20); }));
    std::error_code ec;
    std::filesystem::remove(g_file, ec);
    CHECK(!read_world_size(g_file, &w));

    constexpr uint64_t buffer = 0x4000000;
    CHECK(fill_step(0, buffer) == 0);
    CHECK(fill_step(buffer * 7 / 10, buffer) == 0);
    CHECK(fill_step(buffer * 72 / 100, buffer) == 7);
    CHECK(fill_step(buffer * 85 / 100, buffer) == 8);
    CHECK(fill_step(buffer * 99 / 100, buffer) == 9);
    CHECK(fill_step(buffer, buffer) == 10);
    CHECK(fill_step(buffer * 3, buffer) == 10);
    CHECK(fill_step(buffer, 0) == 0);

    int said = 0;
    CHECK(!say_fill(said, buffer / 2, buffer));
    CHECK(say_fill(said, buffer * 72 / 100, buffer));
    CHECK(!say_fill(said, buffer * 78 / 100, buffer));  // the same step
    CHECK(say_fill(said, buffer * 93 / 100, buffer));
    CHECK(!say_fill(said, buffer * 81 / 100, buffer));  // back down, still above 70 %
    CHECK(!say_fill(said, buffer * 95 / 100, buffer));
    CHECK(!say_fill(said, buffer * 60 / 100, buffer));  // under 70 %: starts over
    CHECK(say_fill(said, buffer * 72 / 100, buffer));

    CHECK(give_retries_back(0, 6, 1, 5, true));
    CHECK(give_retries_back(0, 6, 5, 5, true));
    CHECK(!give_retries_back(0, 6, 0, 5, true));   // nothing was counted
    CHECK(!give_retries_back(0, 6, 6, 5, true));   // not the game's count
    CHECK(!give_retries_back(0, 6, 3, 5, false));  // no save has worked since
    CHECK(!give_retries_back(1, 6, 3, 5, true));   // a save is running
    CHECK(!give_retries_back(0, 7, 3, 5, true));   // a save is pending
    CHECK(!give_retries_back(0, 14, 5, 5, true));  // the game gave up: a later request must not start the tries again

    if (failures) return 1;
    std::printf("save budget: all checks passed\n");
    return 0;
}
