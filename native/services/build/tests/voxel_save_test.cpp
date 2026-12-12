// SPDX-License-Identifier: MIT
#include "../voxel_save.h"
#include <cstdio>
#include <cstdlib>

using namespace kb::voxel_save;
namespace {
int checks;
void check(bool ok, const char* name) {
    ++checks;
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", name);
        std::exit(1);
    }
}

Bytes header() {
    Bytes bytes(header_size, 0xab);
    bytes[0] = 6;
    return bytes;
}

void chunk(Bytes& b, int16_t x, std::initializer_list<Bytes> blocks) {
    const int16_t key[4] = {x, 0, 0, 6};
    const auto* data = reinterpret_cast<const uint8_t*>(key);
    b.insert(b.end(), data, data + sizeof key);
    for (const auto& block : blocks) b.insert(b.end(), block.begin(), block.end());
    b.insert(b.end(), 64 - blocks.size(), 0);
}

// Substitute a literal-cell codec for the engine call only. Keep the v6 length and trailing check bytes.
Bytes compressed(const Cells& cells) {
    const size_t n = sizeof cells + 2;
    Bytes b{static_cast<uint8_t>(0xc0 + (n >> 8)), static_cast<uint8_t>(n)};
    const auto* p = reinterpret_cast<const uint8_t*>(cells.data());
    b.insert(b.end(), p, p + sizeof cells);
    const auto hash = XXH3_64bits(p, sizeof cells);
    b.push_back(static_cast<uint8_t>(hash));
    b.push_back(static_cast<uint8_t>(hash >> 8));
    return b;
}
struct Reader {
    Cells base{};
    int reads = 0, decodes = 0;
    int fail_read = 0, corrupt_decode = 0;
    bool baked(const Brick& brick, Cells& cells) {
        ++reads;
        if (fail_read == reads) return false;
        check(brick[0] >= 6, "inside and touching blocks never require baked data");
        cells = base;
        return true;
    }
    bool decode(View data, Cells& cells) {
        if (data.size() != sizeof cells) return false;
        std::memcpy(cells.data(), data.data(), data.size());
        if (++decodes == corrupt_decode) cells[511] = 0x0214;
        return true;
    }
};
}

int main() {
    const Box grown{{-64, -64, -64}, {64, 64, 64}};
    const Box stock{{-20, -20, -20}, {20, 20, 20}};
    Sizes sizes{};
    for (unsigned level = 1; level <= 5; ++level) sizes[level].fill(40 * std::min(level, 4u));
    for (unsigned level = 1; level <= 5; ++level) {
        const Box zone{{0, 0, 0}, {239, 239, 239}};
        auto bounds = original_zone(zone, sizes, level);
        check(bounds && bounds->lo[0] == 119.5 - sizes[level][0] / 2 &&
              bounds->hi[2] == 119.5 + sizes[level][2] / 2, "look up original size by actual altar level");
    }
    check(!original_zone(grown, sizes, 0) && !original_zone(grown, sizes, 6), "unknown levels refused");
    sizes[1] = {42, 44, 46};
    auto custom = original_zone(grown, sizes, 1);
    check(custom && custom->hi[0] == 21 && custom->lo[1] == -22 && custom->hi[2] == 23, "use table axes, no fixed cap");
    sizes[1][1] = 0;
    check(!original_zone(grown, sizes, 1), "missing axis refused");

    Reader reader;
    Cells edited{};
    edited[511] = 0x0001; // different material even at zero fill
    auto edit = compressed(edited);
    Bytes src = header(), expected = src;
    // Chunk starts at 16 m. Block 0 is inside, 1 touches at 20 m, 2 and 3 are in the ring.
    chunk(src, 32, {{1}, {1}, compressed(reader.base), edit});
    chunk(expected, 32, {{1}, {1}, {0}, edit});
    chunk(src, 64, {{1}, compressed(reader.base)});
    chunk(src, 96, {});
    const Bytes saved = src;
    auto result = compact(src, stock, reader);
    check(result.status == Status::Compacted && result.before == 3 && result.after == 1, "drop cleared and already empty chunks");
    check(src == saved && result.bytes == expected, "touching and single-pair edit retained verbatim, equal ring cleared");
    check(reader.reads == 4, "only present ring blocks read");
    const auto* p = result.bytes.data() + header_size + 8 + 3 + 2;
    uint16_t check_word;
    std::memcpy(&check_word, p + sizeof edited, 2);
    check(check_word == static_cast<uint16_t>(XXH3_64bits(p, sizeof edited)), "kept compressed block check still valid");
    check(compact(expected, stock, reader).status == Status::Unchanged, "second pass stable");
    Cells fill_edit{};
    fill_edit[0] = 0x0100;
    src = header();
    chunk(src, 64, {{1}, compressed(fill_edit)});
    expected = header();
    chunk(expected, 64, {{0}, compressed(fill_edit)});
    check(compact(src, stock, reader).bytes == expected, "a single different fill byte keeps the block");

    // The game loader checks the decoded block, even if the descriptor bytes survive unchanged.
    for (bool protect : {true, false}) {
        reader = {};
        auto broken = compressed(reader.base);
        broken.back() ^= 1;
        src = header();
        chunk(src, protect ? 32 : 64, {broken, {0}, {1}});
        const auto rejected = compact(src, stock, reader);
        check(rejected.status == Status::Invalid && rejected.bytes.empty(),
              protect ? "invalid kept block check vetoes publication" : "invalid ring check vetoes removal");
    }

    reader = {};
    reader.base.fill(0xff01);
    src = header();
    chunk(src, 64, {{2}, {1}, {3}});
    expected = header();
    chunk(expected, 64, {{0}, {1}, {3}});
    check(compact(src, stock, reader).bytes == expected, "uniform descriptors decode material plus one and full fill");
    reader = {};
    reader.base.fill(0xff01);
    reader.fail_read = 2;
    const auto missing = compact(src, stock, reader);
    check(missing.status == Status::Unresolved && missing.bytes.empty(), "missing column cancels even earlier changes");
    reader = {};
    // Two blocks with one different material and identical 16-bit checks (0x21e2).
    Cells collision{};
    collision[511] = 0x0209;
    reader.base[511] = 0x0214;
    check(static_cast<uint16_t>(XXH3_64bits(collision.data(), sizeof collision)) == 0x21e2 &&
          static_cast<uint16_t>(XXH3_64bits(reader.base.data(), sizeof reader.base)) == 0x21e2, "collision fixture");
    src = header();
    chunk(src, 64, {compressed(collision), compressed(reader.base)});
    expected = header();
    chunk(expected, 64, {compressed(collision), {0}});
    check(compact(src, stock, reader).bytes == expected, "equal checks cannot erase one changed pair");
    reader.decodes = 0;
    reader.corrupt_decode = 4; // re-decoding the candidate gives different cells with a valid check
    const auto bad = compact(src, stock, reader);
    check(bad.status == Status::Invalid && bad.bytes.empty(), "validation rejects mismatched retained cells");
    src[0] = 5;
    check(compact(src, stock, reader).status == Status::Invalid, "non-v6 record left unchanged");
    src = saved;
    src.pop_back();
    check(compact(src, stock, reader).status == Status::Invalid, "truncated last chunk vetoes prior changes");
    src = saved;
    src[header_size + 6] = 5;
    check(compact(src, stock, reader).status == Status::Invalid, "unexpected chunk level");
    src = saved;
    src[header_size + 8 + 2] = 0xff;
    check(compact(src, stock, reader).status == Status::Invalid, "oversize compressed block");
    check(stock.touches({-6, 0, 0}) && !stock.touches({-7, 0, 0}), "negative edge and exact face");
    // One key for every position of a 16³ record. Leave an edit in the final block of the final key.
    src = header();
    for (int i = 0; i < 4096; ++i) {
        const int16_t key[4] = {int16_t((i & 15) * 32), int16_t(((i >> 4) & 15) * 32), int16_t((i >> 8) * 32), 6};
        const auto* data = reinterpret_cast<const uint8_t*>(key);
        src.insert(src.end(), data, data + sizeof key);
        src.insert(src.end(), 64, 0);
    }
    src.back() = 2;
    src[src.size() - 2] = 1;
    expected = header();
    expected.insert(expected.end(), src.end() - 72, src.end());
    expected[expected.size() - 2] = 0;
    reader = {};
    result = compact(src, stock, reader);
    check(result.before == 4096 && result.after == 1 && result.bytes == expected, "final edit at the collection limit");
    chunk(src, 512, {});
    check(compact(src, stock, reader).status == Status::Invalid, "unexpected extra key refused");
    std::printf("voxel save: %d checks passed\n", checks);
}
