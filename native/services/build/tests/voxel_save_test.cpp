// SPDX-License-Identifier: MIT
#include "../voxel_save.h"
#include <cstdio>
#include <cstdlib>
#include <limits>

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

    // ---- Session-scoped compaction cache tests (Tier 1 exact + Tier 2 incremental + invalidation + LRU) ----
    {
        const CacheScope base_scope{1, 0x1000, 100, 100};
        Cache cache;

        // 1. Tier 1 exact record cache hit for Compacted: 0 reads, 0 decodes, byte-identical to fresh compact().
        src = header();
        chunk(src, 32, {{1}, {1}, compressed(reader.base), edit});
        chunk(src, 64, {{1}, compressed(reader.base)});
        chunk(src, 96, {});
        reader = {};
        const auto fresh = compact(src, stock, reader);
        check(fresh.status == Status::Compacted, "fresh compact baseline");

        reader = {};
        const auto cold = cache.compact(base_scope, grown, stock, src, reader);
        check(cold.hit == CacheHit::Cold && cold.result.status == Status::Compacted &&
              cold.result.bytes == fresh.bytes && cold.result.before == fresh.before &&
              cold.result.after == fresh.after && reader.reads == 4 && reader.decodes > 0,
              "cache cold miss compacts identically to fresh compact");
        check(cache.entry_count() == 1 && cache.total_bytes() > 0, "compacted entry cached");

        reader = {};
        const auto t1 = cache.compact(base_scope, grown, stock, src, reader);
        check(t1.hit == CacheHit::Tier1Exact && t1.result.status == Status::Compacted &&
              t1.result.bytes == fresh.bytes && t1.result.before == fresh.before &&
              t1.result.after == fresh.after && reader.reads == 0 && reader.decodes == 0,
              "Tier 1 exact hit for Compacted does 0 reads and 0 decodes");

        // Box padding lane [3] and -0.0f vs +0.0f still hit Tier 1.
        Box padded_grown = grown;
        padded_grown.lo[3] = 12345.0f;
        padded_grown.hi[3] = -98765.0f;
        Box neg_zero_stock = stock;
        Box zero_box{{-0.0f, -64.0f, -64.0f, 1.0f}, {64.0f, 64.0f, 64.0f, 2.0f}};
        Box pos_zero_box{{+0.0f, -64.0f, -64.0f, 99.0f}, {64.0f, 64.0f, 64.0f, -99.0f}};
        reader = {};
        const auto padded_hit = cache.compact(base_scope, padded_grown, neg_zero_stock, src, reader);
        check(padded_hit.hit == CacheHit::Tier1Exact && reader.reads == 0 && reader.decodes == 0,
              "box padding lane [3] ignored by RegionKey");
        reader = {};
        (void)cache.compact(base_scope, zero_box, stock, src, reader);
        reader = {};
        const auto nz_hit = cache.compact(base_scope, pos_zero_box, stock, src, reader);
        check(nz_hit.hit == CacheHit::Tier1Exact && reader.reads == 0 && reader.decodes == 0,
              "-0.0f and +0.0f box bounds normalize identically");

        // 2. Tier 1 exact record cache hit for Unchanged: 0 reads, 0 decodes.
        Bytes unchanged_src = header();
        chunk(unchanged_src, 32, {{1}, {1}, {0}, edit});
        const Box unchanged_box{{-80, -80, -80}, {80, 80, 80}};
        reader = {};
        const auto unc_cold = cache.compact(base_scope, unchanged_box, stock, unchanged_src, reader);
        check(unc_cold.hit == CacheHit::Cold && unc_cold.result.status == Status::Unchanged &&
              unc_cold.result.bytes.empty() && reader.reads == 1 && reader.decodes == 1,
              "Unchanged record cold pass reads and decodes");
        reader = {};
        const auto unc_hit = cache.compact(base_scope, unchanged_box, stock, unchanged_src, reader);
        check(unc_hit.hit == CacheHit::Tier1Exact && unc_hit.result.status == Status::Unchanged &&
              unc_hit.result.bytes.empty() && reader.reads == 0 && reader.decodes == 0,
              "Tier 1 exact hit for Unchanged skips decode and baked reads");

        // 3. Subtle safety: Unchanged record with a corrupt inside-stock block that later gains a clearable chunk.
        {
            Cache sub_cache;
            reader = {};
            auto broken = compressed(reader.base);
            broken.back() ^= 1;
            Bytes u_broken = header();
            chunk(u_broken, 32, {broken}); // block 0 is inside stock; nothing cleared -> Unchanged
            const auto u1 = sub_cache.compact(base_scope, grown, stock, u_broken, reader);
            check(u1.result.status == Status::Unchanged, "corrupt inside-stock alone returns Unchanged");
            // Now add a clearable ring chunk -> changed == true -> validate_incremental MUST decode chunk 32's kept block!
            Bytes u_broken_plus = u_broken;
            chunk(u_broken_plus, 64, {{1}});
            reader = {};
            const auto u2 = sub_cache.compact(base_scope, grown, stock, u_broken_plus, reader);
            reader = {};
            const auto ref_u2 = compact(u_broken_plus, stock, reader);
            check(u2.result.status == Status::Invalid && ref_u2.status == Status::Invalid && u2.result.bytes.empty(),
                  "Tier 2 validates unvalidated inside-stock blocks from prior Unchanged entry");
        }

        // 4. Tier 2 incremental compaction on a full 4,096-chunk altar:
        //    edit 1 block, reorder chunks, remove 1 chunk, add 1 chunk.
        {
            Cache big_cache;
            Bytes big = header();
            // Fill 4096 chunks all outside stock (x in [64..544], y in [0..480], z in [0..480]).
            for (int i = 0; i < 4096; ++i) {
                const int16_t key[4] = {
                    int16_t(64 + (i & 15) * 32),
                    int16_t(((i >> 4) & 15) * 32),
                    int16_t(((i >> 8) & 15) * 32),
                    6,
                };
                const auto* data = reinterpret_cast<const uint8_t*>(key);
                big.insert(big.end(), data, data + sizeof key);
                // Block 0 = uniform air matching base (cleared), block 1 = uniform edit (kept) on every 32nd chunk.
                big.push_back(1);
                big.push_back((i % 32 == 0) ? 2 : 0);
                big.insert(big.end(), 62, 0);
            }
            reader = {};
            const auto ref_big = compact(big, stock, reader);
            check(ref_big.status == Status::Compacted && ref_big.before == 4096 && ref_big.after == 128,
                  "4096-chunk reference compaction");
            reader = {};
            const auto big_cold = big_cache.compact(base_scope, grown, stock, big, reader);
            check(big_cold.hit == CacheHit::Cold && big_cold.result.status == Status::Compacted &&
                  big_cold.result.bytes == ref_big.bytes && big_cold.rebuilt_chunks == 4096 &&
                  big_cold.reused_chunks == 0,
                  "4096-chunk cold cache fill matches reference");

            // Tier 1 exact hit on 4096-chunk altar.
            reader = {};
            const auto big_t1 = big_cache.compact(base_scope, grown, stock, big, reader);
            check(big_t1.hit == CacheHit::Tier1Exact && big_t1.result.bytes == ref_big.bytes &&
                  reader.reads == 0 && reader.decodes == 0,
                  "4096-chunk Tier 1 hit does 0 reads and 0 decodes");

            // Edit 1 block in 1 chunk (chunk index 1000, replace block 2 with compressed(edited)).
            Bytes big_edited;
            const size_t chunk_stride = 72;
            const size_t edit_idx = 1000;
            const size_t edit_off = header_size + edit_idx * chunk_stride;
            big_edited.insert(big_edited.end(), big.begin(), big.begin() + edit_off + 8 + 2);
            big_edited.insert(big_edited.end(), edit.begin(), edit.end());
            big_edited.insert(big_edited.end(), big.begin() + edit_off + 8 + 3, big.end());

            reader = {};
            const auto ref_edited = compact(big_edited, stock, reader);
            reader = {};
            const auto big_t2 = big_cache.compact(base_scope, grown, stock, big_edited, reader);
            check(big_t2.hit == CacheHit::Tier2Chunk && big_t2.result.status == Status::Compacted &&
                  big_t2.reused_chunks == 4095 && big_t2.rebuilt_chunks == 1 &&
                  big_t2.result.bytes == ref_edited.bytes && big_t2.result.before == ref_edited.before &&
                  big_t2.result.after == ref_edited.after,
                  "4096-chunk Tier 2 edit reuses 4095 chunks, rebuilds 1, byte-identical output");
            // Only the 1 modified chunk (2 present ring blocks: block 0 uniform + block 2 compressed) was read,
            // and only block 2 (1 in loop + 2 in validate = 3 decodes) was decoded!
            check(reader.reads == 2 && reader.decodes == 3,
                  "4096-chunk Tier 2 edit reads and decodes ONLY the single modified chunk");

            // Reorder chunks (simulating VoxelStore hash-map rehash): all 4096 chunks reused, 0 reads, 0 decodes!
            Bytes big_reordered = header();
            // Place chunks in reverse order from big_edited (first chunk_0..999, chunk_1000, chunk_1001..4095 -> reverse).
            std::vector<View> raw_chunks;
            {
                View in = View(big_edited).subspan(header_size);
                while (!in.empty()) {
                    const uint8_t* p = in.data();
                    Chunk c;
                    check(read_chunk(in, c), "parse chunk for reorder");
                    raw_chunks.emplace_back(p, static_cast<size_t>(in.data() - p));
                }
            }
            for (auto it = raw_chunks.rbegin(); it != raw_chunks.rend(); ++it)
                big_reordered.insert(big_reordered.end(), it->begin(), it->end());
            reader = {};
            const auto ref_reordered = compact(big_reordered, stock, reader);
            reader = {};
            const auto big_reord_res = big_cache.compact(base_scope, grown, stock, big_reordered, reader);
            check(big_reord_res.hit == CacheHit::Tier2Chunk && big_reord_res.result.status == Status::Compacted &&
                  big_reord_res.reused_chunks == 4096 && big_reord_res.rebuilt_chunks == 0 &&
                  reader.reads == 0 && reader.decodes == 0 && big_reord_res.result.bytes == ref_reordered.bytes,
                  "4096-chunk reorder reuses all 4096 chunks with 0 reads/decodes and matches fresh compact");

            // Remove 1 chunk -> 4095 reused, 0 rebuilt, 0 reads, 0 decodes.
            Bytes big_removed = header();
            for (size_t i = 0; i + 1 < raw_chunks.size(); ++i)
                big_removed.insert(big_removed.end(), raw_chunks[i].begin(), raw_chunks[i].end());
            reader = {};
            const auto ref_removed = compact(big_removed, stock, reader);
            reader = {};
            const auto big_rem_res = big_cache.compact(base_scope, grown, stock, big_removed, reader);
            check(big_rem_res.hit == CacheHit::Tier2Chunk && big_rem_res.reused_chunks == 4095 &&
                  big_rem_res.rebuilt_chunks == 0 && reader.reads == 0 && reader.decodes == 0 &&
                  big_rem_res.result.bytes == ref_removed.bytes,
                  "removing 1 chunk from 4096-chunk altar does 0 reads/decodes and matches fresh compact");

            // Add 1 brand-new chunk back -> 4095 reused, 1 rebuilt!
            Bytes big_added = big_removed;
            chunk(big_added, 640, {{1}, edit});
            reader = {};
            const auto ref_added = compact(big_added, stock, reader);
            reader = {};
            const auto big_add_res = big_cache.compact(base_scope, grown, stock, big_added, reader);
            check(big_add_res.hit == CacheHit::Tier2Chunk && big_add_res.reused_chunks == 4095 &&
                  big_add_res.rebuilt_chunks == 1 && reader.reads == 2 && reader.decodes == 3 &&
                  big_add_res.result.bytes == ref_added.bytes,
                  "adding 1 new chunk to 4095-chunk altar reads/decodes only the new chunk and matches fresh compact");
        }

        // 5. Cache invalidation on stock, box, material header, session, editor_tag, columns_x, columns_z, clear().
        {
            Cache inv_cache;
            Bytes rec = header();
            chunk(rec, 64, {{1}, edit});
            reader = {};
            check(inv_cache.compact(base_scope, grown, stock, rec, reader).hit == CacheHit::Cold, "seed inv_cache");
            check(inv_cache.compact(base_scope, grown, stock, rec, reader).hit == CacheHit::Tier1Exact, "seeded hit");

            // stock change (altar level upgrade)
            const Box stock_lvl2{{-40, -40, -40}, {40, 40, 40}};
            reader = {};
            const auto upg = inv_cache.compact(base_scope, grown, stock_lvl2, rec, reader);
            check(upg.hit == CacheHit::Cold && reader.reads == 0 && upg.result.status == Status::Unchanged,
                  "stock change misses cache and recomputes for new stock");

            // box change
            const Box moved_box{{-60, -64, -64}, {68, 64, 64}};
            reader = {};
            check(inv_cache.compact(base_scope, moved_box, stock, rec, reader).hit == CacheHit::Cold && reader.reads == 2,
                  "box change misses cache");

            // material header byte change (1 bit flipped)
            Bytes rec_hdr = rec;
            rec_hdr[100] ^= 1;
            reader = {};
            check(inv_cache.compact(base_scope, grown, stock, rec_hdr, reader).hit == CacheHit::Cold && reader.reads == 2,
                  "header byte change misses both Tier 1 and Tier 2");

            // session change clears entire cache
            const CacheScope diff_session{2, base_scope.editor_tag, base_scope.columns_x, base_scope.columns_z};
            reader = {};
            check(inv_cache.compact(diff_session, grown, stock, rec, reader).hit == CacheHit::Cold &&
                  inv_cache.entry_count() == 1,
                  "session change clears cache");

            // editor_tag change clears entire cache
            const CacheScope diff_editor{2, 0x2000, base_scope.columns_x, base_scope.columns_z};
            reader = {};
            check(inv_cache.compact(diff_editor, grown, stock, rec, reader).hit == CacheHit::Cold &&
                  inv_cache.entry_count() == 1,
                  "editor_tag change clears cache");

            // columns_x change clears entire cache
            const CacheScope diff_cx{2, 0x2000, 101, base_scope.columns_z};
            reader = {};
            check(inv_cache.compact(diff_cx, grown, stock, rec, reader).hit == CacheHit::Cold &&
                  inv_cache.entry_count() == 1,
                  "columns_x change clears cache");

            // columns_z change clears entire cache
            const CacheScope diff_cz{2, 0x2000, 101, 101};
            reader = {};
            check(inv_cache.compact(diff_cz, grown, stock, rec, reader).hit == CacheHit::Cold &&
                  inv_cache.entry_count() == 1,
                  "columns_z change clears cache");

            // explicit clear()
            inv_cache.clear();
            check(inv_cache.entry_count() == 0 && inv_cache.total_bytes() == 0, "clear() empties cache");
            reader = {};
            check(inv_cache.compact(diff_cz, grown, stock, rec, reader).hit == CacheHit::Cold,
                  "after clear() next compaction is cold");
        }

        // 6. Failure safety: Unresolved / Invalid / corrupt_decode never cached and never poison prior cache entry.
        {
            Cache safe_cache;
            Bytes rec = header();
            chunk(rec, 64, {{1}, edit});

            // Cold Unresolved is NOT cached.
            reader = {};
            reader.fail_read = 1;
            const auto unres = safe_cache.compact(base_scope, grown, stock, rec, reader);
            check(unres.result.status == Status::Unresolved && safe_cache.entry_count() == 0,
                  "Unresolved is never cached");

            // Cold Invalid (truncated) is NOT cached.
            Bytes trunc = rec;
            trunc.pop_back();
            reader = {};
            check(safe_cache.compact(base_scope, grown, stock, trunc, reader).result.status == Status::Invalid &&
                  safe_cache.entry_count() == 0,
                  "Invalid record is never cached");

            // Seed a valid entry.
            reader = {};
            const auto good = safe_cache.compact(base_scope, grown, stock, rec, reader);
            check(good.result.status == Status::Compacted && safe_cache.entry_count() == 1, "seed valid entry");

            // Tier 2 with Unresolved on a modified chunk rejects AND preserves prior valid entry!
            Bytes rec2 = rec;
            chunk(rec2, 96, {{1}, edit});
            reader = {};
            reader.fail_read = 1;
            const auto t2_unres = safe_cache.compact(base_scope, grown, stock, rec2, reader);
            check(t2_unres.result.status == Status::Unresolved && t2_unres.result.bytes.empty(),
                  "Tier 2 Unresolved on new chunk fails safely");
            reader = {};
            const auto still_good = safe_cache.compact(base_scope, grown, stock, rec, reader);
            check(still_good.hit == CacheHit::Tier1Exact && still_good.result.bytes == good.result.bytes &&
                  reader.reads == 0 && reader.decodes == 0,
                  "Tier 2 Unresolved leaves prior valid cache entry intact");

            // Tier 2 with corrupt_decode on modified chunk rejects AND preserves prior valid entry!
            reader = {};
            Cells collision{};
            collision[511] = 0x0209;
            reader.base[511] = 0x0214;
            Bytes rec_cd1 = header();
            chunk(rec_cd1, 64, {compressed(reader.base)});
            const Box cd_box{{-70, -70, -70}, {70, 70, 70}};
            const auto cd_seed = safe_cache.compact(base_scope, cd_box, stock, rec_cd1, reader);
            check(cd_seed.result.status == Status::Compacted, "seed corrupt_decode Tier 2 base");

            Bytes rec_cd2 = rec_cd1;
            chunk(rec_cd2, 96, {compressed(collision), compressed(reader.base)});
            reader.decodes = 0;
            reader.corrupt_decode = 4; // triggers during validate_chunks on chunk 96
            const auto cd_bad = safe_cache.compact(base_scope, cd_box, stock, rec_cd2, reader);
            check(cd_bad.result.status == Status::Invalid && cd_bad.result.bytes.empty(),
                  "Tier 2 rejects corrupt_decode on modified chunk");
            reader.corrupt_decode = 0;
            reader.reads = 0;
            reader.decodes = 0;
            const auto cd_still_good = safe_cache.compact(base_scope, cd_box, stock, rec_cd1, reader);
            check(cd_still_good.hit == CacheHit::Tier1Exact && cd_still_good.result.bytes == cd_seed.result.bytes &&
                  reader.reads == 0 && reader.decodes == 0,
                  "Tier 2 corrupt_decode leaves prior valid cache entry intact");
        }

        // 7. Bounded LRU eviction: entry-count cap, byte-budget cap, and oversized single entry refusal.
        {
            Bytes rec = header();
            chunk(rec, 64, {{1}}); // compacts to header_size (4097 B) + 1 ChunkSummary (40 B) = 4137 B

            // 7a. Entry-count LRU eviction (max 3 entries).
            Cache lru_count(3, 1024 * 1024);
            auto box_i = [](int i) { return Box{{float(-64 - i * 4), -64, -64}, {float(64 + i * 4), 64, 64}}; };
            reader = {};
            for (int i = 0; i < 3; ++i)
                check(lru_count.compact(base_scope, box_i(i), stock, rec, reader).hit == CacheHit::Cold, "fill LRU");
            check(lru_count.entry_count() == 3, "3 entries in LRU");
            // Touch box 0 so box 1 becomes the oldest!
            reader = {};
            check(lru_count.compact(base_scope, box_i(0), stock, rec, reader).hit == CacheHit::Tier1Exact, "touch box 0");
            // Insert box 3 -> evicts box 1, keeps 0, 2, 3.
            reader = {};
            check(lru_count.compact(base_scope, box_i(3), stock, rec, reader).hit == CacheHit::Cold, "insert box 3");
            check(lru_count.entry_count() == 3, "LRU stays capped at 3 entries");
            reader = {};
            check(lru_count.compact(base_scope, box_i(0), stock, rec, reader).hit == CacheHit::Tier1Exact, "box 0 survived");
            check(lru_count.compact(base_scope, box_i(2), stock, rec, reader).hit == CacheHit::Tier1Exact, "box 2 survived");
            check(lru_count.compact(base_scope, box_i(3), stock, rec, reader).hit == CacheHit::Tier1Exact, "box 3 survived");
            check(lru_count.compact(base_scope, box_i(1), stock, rec, reader).hit == CacheHit::Cold, "box 1 was evicted");

            // 7b. Byte-budget LRU eviction: budget fits exactly 2 entries (2 * (header_size + sizeof(ChunkSummary))).
            const size_t one_entry_bytes = header_size + sizeof(ChunkSummary);
            Cache lru_bytes(64, one_entry_bytes * 2);
            reader = {};
            check(lru_bytes.compact(base_scope, box_i(0), stock, rec, reader).hit == CacheHit::Cold, "byte LRU 0");
            check(lru_bytes.compact(base_scope, box_i(1), stock, rec, reader).hit == CacheHit::Cold, "byte LRU 1");
            check(lru_bytes.entry_count() == 2 && lru_bytes.total_bytes() == one_entry_bytes * 2,
                  "byte LRU holds 2 entries at exact budget");
            check(lru_bytes.compact(base_scope, box_i(2), stock, rec, reader).hit == CacheHit::Cold, "byte LRU 2");
            check(lru_bytes.entry_count() == 2 && lru_bytes.total_bytes() <= lru_bytes.max_bytes(),
                  "byte LRU evicts oldest to stay within max_bytes");
            check(lru_bytes.compact(base_scope, box_i(0), stock, rec, reader).hit == CacheHit::Cold, "oldest box 0 evicted by byte cap");

            // 7c. Oversized single entry (> max_bytes) is never retained and does NOT evict other entries.
            Bytes huge = header();
            for (int c = 0; c < 8; ++c) chunk(huge, int16_t(64 + c * 32), {{1}, edit});
            const size_t before_count = lru_bytes.entry_count();
            const size_t before_bytes = lru_bytes.total_bytes();
            reader = {};
            const auto huge_res = lru_bytes.compact(base_scope, box_i(99), stock, huge, reader);
            check(huge_res.result.status == Status::Compacted &&
                  lru_bytes.entry_count() == before_count && lru_bytes.total_bytes() == before_bytes,
                  "oversized single entry is compacted cleanly, not retained, and does not evict existing entries");
            reader = {};
            check(lru_bytes.compact(base_scope, box_i(99), stock, huge, reader).hit == CacheHit::Cold,
                  "oversized entry stays uncached");

            // 7d. Oversized update to an EXISTING cached region neither enters nor evicts that valid entry.
            const Box existing_box = box_i(2);
            reader = {};
            check(lru_bytes.compact(base_scope, existing_box, stock, rec, reader).hit == CacheHit::Tier1Exact,
                  "existing box 2 cached before oversized update");
            const size_t before_upd_count = lru_bytes.entry_count();
            const size_t before_upd_bytes = lru_bytes.total_bytes();
            reader = {};
            const auto huge_upd = lru_bytes.compact(base_scope, existing_box, stock, huge, reader);
            check(huge_upd.result.status == Status::Compacted &&
                  lru_bytes.entry_count() == before_upd_count && lru_bytes.total_bytes() == before_upd_bytes,
                  "oversized update to existing cached region preserves existing entry");
            reader = {};
            check(lru_bytes.compact(base_scope, existing_box, stock, rec, reader).hit == CacheHit::Tier1Exact &&
                  reader.reads == 0 && reader.decodes == 0,
                  "prior valid entry for same region still hits Tier 1 after oversized update refused");

            // 7e. SIZE_MAX byte budget does not overflow during eviction check.
            Cache huge_budget(64, std::numeric_limits<size_t>::max());
            reader = {};
            check(huge_budget.compact(base_scope, box_i(0), stock, rec, reader).hit == CacheHit::Cold &&
                  huge_budget.entry_count() == 1,
                  "SIZE_MAX max_bytes commits first entry without overflow");
            check(huge_budget.compact(base_scope, box_i(1), stock, rec, reader).hit == CacheHit::Cold &&
                  huge_budget.entry_count() == 2,
                  "SIZE_MAX max_bytes commits second entry without overflow");
        }

        // 8. FlatKeySet capacity/growth, BoxKey NaN/Inf/subnormal, header boundaries, Tier 2 corruption & transitions.
        {
            // 8a. FlatKeySet: rejects 0, handles 4096 keys without error, rejects duplicates, grows past 4096.
            FlatKeySet fks(4096);
            check(!fks.insert(0), "FlatKeySet rejects sentinel 0");
            for (uint64_t k = 1; k <= 5000; ++k) {
                const uint64_t v6_key = (uint64_t{6} << 48) | k;
                check(fks.insert(v6_key), "FlatKeySet inserts distinct key");
                check(!fks.insert(v6_key), "FlatKeySet rejects duplicate key");
            }

            // 8b. NaN / Inf in box or stock never cache or falsely hit; NaN / Inf in padding lane [3] still hit Tier 1.
            Cache float_cache;
            Bytes rec = header();
            chunk(rec, 64, {{1}, edit});
            const float qnan = std::numeric_limits<float>::quiet_NaN();
            const float inf = std::numeric_limits<float>::infinity();
            const Box nan_box{{qnan, -64, -64}, {64, 64, 64}};
            const Box inf_box{{-inf, -64, -64}, {64, 64, 64}};
            const Box nan_stock{{qnan, -20, -20}, {20, 20, 20}};
            reader = {};
            const auto nan_r1 = float_cache.compact(base_scope, nan_box, stock, rec, reader);
            check(nan_r1.hit == CacheHit::Cold && nan_r1.result.status == Status::Compacted &&
                  float_cache.entry_count() == 0, "NaN box is never cached");
            reader = {};
            const auto nan_r2 = float_cache.compact(base_scope, nan_box, stock, rec, reader);
            check(nan_r2.hit == CacheHit::Cold && float_cache.entry_count() == 0,
                  "identical NaN box bits never falsely hit cache");
            reader = {};
            check(float_cache.compact(base_scope, inf_box, stock, rec, reader).hit == CacheHit::Cold &&
                  float_cache.entry_count() == 0, "Inf box is never cached");
            reader = {};
            check(float_cache.compact(base_scope, grown, nan_stock, rec, reader).hit == CacheHit::Cold &&
                  float_cache.entry_count() == 0, "NaN stock is never cached");
            // Padding lane [3] containing NaN / Inf is strictly ignored.
            Box pad_nan_grown = grown;
            pad_nan_grown.lo[3] = qnan;
            pad_nan_grown.hi[3] = inf;
            Box pad_nan_stock = stock;
            pad_nan_stock.lo[3] = -inf;
            pad_nan_stock.hi[3] = qnan;
            reader = {};
            check(float_cache.compact(base_scope, grown, stock, rec, reader).hit == CacheHit::Cold &&
                  float_cache.entry_count() == 1, "seed finite box");
            reader = {};
            check(float_cache.compact(base_scope, pad_nan_grown, pad_nan_stock, rec, reader).hit == CacheHit::Tier1Exact &&
                  reader.reads == 0 && reader.decodes == 0,
                  "NaN/Inf in padding lane [3] ignored by RegionKey and box_finite");
            // Subnormal float bound stays distinct from +0.0f.
            const float sub = std::numeric_limits<float>::denorm_min();
            const Box sub_box{{sub, -64, -64}, {64, 64, 64}};
            const Box z_box{{0.0f, -64, -64}, {64, 64, 64}};
            check(!(make_box_key(sub_box) == make_box_key(z_box)), "subnormal bound distinct from 0.0f");
            // Extreme float zone overflowing stock to Inf is rejected by original_zone.
            Sizes big_sizes = sizes;
            big_sizes[1] = {std::numeric_limits<float>::max(), 40.0f, 40.0f};
            const Box near_max{{std::numeric_limits<float>::max() * 0.75f, -20.0f, -20.0f},
                               {std::numeric_limits<float>::max() * 0.9f, 20.0f, 20.0f}};
            check(!original_zone(near_max, big_sizes, 1), "original_zone rejects Inf overflow");

            // 8c. Header boundary bytes (byte 0, byte 1, byte header_size - 1) strictly miss both Tier 1 and Tier 2.
            Cache hdr_cache;
            reader = {};
            check(hdr_cache.compact(base_scope, grown, stock, rec, reader).hit == CacheHit::Cold, "seed hdr_cache");
            for (size_t pos : {size_t{1}, header_size - 1}) {
                Bytes flipped = rec;
                flipped[pos] ^= 0x80;
                reader = {};
                const auto r = hdr_cache.compact(base_scope, grown, stock, flipped, reader);
                check(r.hit == CacheHit::Cold && r.reused_chunks == 0 && r.rebuilt_chunks == 1,
                      "header first/last material byte flip misses both Tier 1 and Tier 2");
            }
            Bytes bad_ver = rec;
            bad_ver[0] = 7;
            reader = {};
            check(hdr_cache.compact(base_scope, grown, stock, bad_ver, reader).result.status == Status::Invalid &&
                  reader.reads == 0, "version byte flip rejected without cache hit");

            // 8d. Unchanged -> Compacted catches corrupt_decode on untouched inside-stock compressed block!
            {
                Cache cd_cache;
                reader = {};
                Cells collision{};
                collision[511] = 0x0209;
                Bytes u_rec = header();
                chunk(u_rec, 32, {compressed(collision)}); // inside stock -> Unchanged, validated == 0
                const auto r1 = cd_cache.compact(base_scope, grown, stock, u_rec, reader);
                check(r1.result.status == Status::Unchanged && reader.decodes == 0, "seed Unchanged inside-stock");
                // Add a clearable uniform ring chunk so record transitions Unchanged -> Compacted.
                Bytes c_rec = u_rec;
                chunk(c_rec, 64, {{1}});
                // Force corrupt_decode on the 2nd decode of chunk 32's inside-stock block during validate_chunks.
                // Chunk 64 block 0 is uniform {1} (doesn't call reader.decode), so decodes 1 & 2 are chunk 32's block 0!
                reader.decodes = 0;
                reader.corrupt_decode = 2;
                const auto r2 = cd_cache.compact(base_scope, grown, stock, c_rec, reader);
                check(r2.result.status == Status::Invalid && r2.result.bytes.empty(),
                      "Unchanged -> Compacted catches corrupt_decode on untouched inside-stock block");
                // And the prior Unchanged entry was NOT marked validated or overwritten!
                reader.corrupt_decode = 0;
                reader.reads = 0;
                reader.decodes = 0;
                const auto r3 = cd_cache.compact(base_scope, grown, stock, u_rec, reader);
                check(r3.hit == CacheHit::Tier1Exact && r3.result.status == Status::Unchanged,
                      "failed Unchanged -> Compacted preserves prior Unchanged entry");
            }

            // 8e. Compacted -> Unchanged -> Compacted validates newly-added inside-stock chunk from the Unchanged pass.
            {
                Cache trans_cache;
                reader = {};
                Bytes p1 = header();
                chunk(p1, 32, {{1}});           // inside stock
                chunk(p1, 64, {{1}});           // ring matching base -> cleared -> Compacted
                const auto r1 = trans_cache.compact(base_scope, grown, stock, p1, reader);
                check(r1.result.status == Status::Compacted, "Compacted -> Unchanged -> Compacted step 1");
                // Step 2: remove clearable chunk 64, add chunk 0 with corrupt inside-stock block -> Unchanged!
                auto broken = compressed(reader.base);
                broken.back() ^= 1;
                Bytes p2 = header();
                chunk(p2, 0, {broken});         // inside stock, new -> validated = 0
                chunk(p2, 32, {{1}});           // reused from p1 -> validated = 1
                reader = {};
                const auto r2 = trans_cache.compact(base_scope, grown, stock, p2, reader);
                check(r2.hit == CacheHit::Tier2Chunk && r2.result.status == Status::Unchanged,
                      "Compacted -> Unchanged -> Compacted step 2 transitions to Unchanged");
                // Step 3: re-add clearable chunk 64 -> must validate chunk 0 and reject!
                Bytes p3 = p2;
                chunk(p3, 64, {{1}});
                reader = {};
                const auto r3 = trans_cache.compact(base_scope, grown, stock, p3, reader);
                check(r3.result.status == Status::Invalid && r3.result.bytes.empty(),
                      "Compacted -> Unchanged -> Compacted step 3 rejects unvalidated corrupt chunk from Unchanged pass");
            }

            // 8f. Tier 2 duplicate chunk key and truncated trailing chunk fail safely without poisoning prior entry.
            {
                Cache dup_cache;
                reader = {};
                const auto seeded = dup_cache.compact(base_scope, grown, stock, rec, reader);
                check(seeded.result.status == Status::Compacted, "seed dup/trunc safety cache");
                Bytes dup = rec;
                chunk(dup, 64, {{1}, edit}); // duplicate key x=64
                reader = {};
                check(dup_cache.compact(base_scope, grown, stock, dup, reader).result.status == Status::Invalid,
                      "Tier 2 duplicate key rejected");
                Bytes trunc_t2 = rec;
                chunk(trunc_t2, 96, {{1}});
                trunc_t2.pop_back(); // truncated trailing chunk
                reader = {};
                check(dup_cache.compact(base_scope, grown, stock, trunc_t2, reader).result.status == Status::Invalid,
                      "Tier 2 truncated trailing chunk rejected");
                reader = {};
                const auto still_ok = dup_cache.compact(base_scope, grown, stock, rec, reader);
                check(still_ok.hit == CacheHit::Tier1Exact && still_ok.result.bytes == seeded.result.bytes &&
                      reader.reads == 0 && reader.decodes == 0,
                      "duplicate/truncated Tier 2 failures preserve prior valid cache entry");
            }
        }
    }

    std::printf("voxel save: %d checks passed\n", checks);
}
