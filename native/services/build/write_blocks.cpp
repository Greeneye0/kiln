// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's prepared block writer behind the terrain action)
// write_blocks (since 0.2.0-dev.32.18; managed Build.ApplyPatches and Build.StartPatchJob): whole commit blocks a caller
// prepared, in one call. Per block, in order: read it, set its cells (a cell with an expected value only while the world
// still holds that value), commit it once when a cell changed (vox_commit_block: the same store commit write uses), read
// it back. Zones and player bases are checked on every block's changed cells before anything commits; the transient
// journal is told before the commits, as write tells it; Kiln save regions are kept once for the call. kiln_build.h
// ("Prepared block writes") is the contract. Everything here runs on the tick thread.
#include <algorithm>
#include <chrono>
#include <cstddef>
#include <limits>

#include "internal.h"

namespace kb {
namespace {

constexpr size_t kBlockCells = static_cast<size_t>(kBlock) * kBlock * kBlock;
const uint32_t kBlockDims[3] = {kBlock, kBlock, kBlock};

// a multiple of the block edge (also below zero: -8 % 8 == 0 in C++)
bool on_block_grid(int32_t v) { return v % static_cast<int32_t>(kBlock) == 0; }

double ms_since(std::chrono::steady_clock::time_point t0) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
}

}  // namespace

KilnResult vox_write_blocks(const KilnBuildBlockWrite* w, KilnBuildBlockResult* result, uint32_t zone_action) {
    if (!w || w->size < sizeof(KilnBuildBlockWrite)) return KILN_ERR_INVALID_ARGUMENT;
    if (result && result->size < sizeof(KilnBuildBlockResult)) return KILN_ERR_INVALID_ARGUMENT;
    KilnBuildBlockResult r{};
    r.size = sizeof r;
    r.at = UINT32_MAX;
    auto finish = [&](KilnResult rc) {
        if (rc == KILN_OK) r.at = r.done;
        if (result) {
            const uint32_t sz = result->size;
            *result = r;
            result->size = sz;
        }
        if (rc != KILN_OK) S.refused.fetch_add(1, std::memory_order_relaxed);
        return rc;
    };

    // ---- the request ----
    const bool transient = (w->flags & KILN_BUILD_F_TRANSIENT) != 0;
    const bool game_save = (w->flags & KILN_BUILD_F_GAME_SAVE) != 0;
    const bool unloaded = (w->flags & KILN_BUILD_F_UNLOADED) != 0;
    if (w->edge != kBlock || w->reserved != 0 || (w->flags & KILN_BUILD_F_DRY_RUN) || (transient && (unloaded || game_save)))
        return finish(KILN_ERR_INVALID_ARGUMENT);
    if (!tick_thread()) return finish(KILN_ERR_WRONG_THREAD);
    if (w->count == 0) {
        r.flags = KILN_BUILD_R_VERIFIED;
        return finish(KILN_OK);
    }
    if (!w->origins || !w->cells) return finish(KILN_ERR_INVALID_ARGUMENT);
    const size_t n = w->count;
    constexpr auto max_bytes = static_cast<size_t>(std::numeric_limits<std::ptrdiff_t>::max());
    if (n > max_bytes / (kBlockCells * sizeof(KilnVoxel)) || n > max_bytes / (3 * sizeof(int32_t)))
        return finish(KILN_ERR_INVALID_ARGUMENT);
    const size_t total_cells = n * kBlockCells;
    {
        std::vector<std::array<int32_t, 3>> keys(n);
        for (size_t i = 0; i < n; ++i) {
            const int32_t* o = w->origins + 3 * i;
            if (!on_block_grid(o[0]) || !on_block_grid(o[1]) || !on_block_grid(o[2]) || !box_ok(o, kBlockDims, nullptr))
                return finish(KILN_ERR_INVALID_ARGUMENT);
            keys[i] = {o[0], o[1], o[2]};
        }
        // one block given twice would be read twice before either commit, and its second commit would undo the first
        std::sort(keys.begin(), keys.end());
        if (std::adjacent_find(keys.begin(), keys.end()) != keys.end()) return finish(KILN_ERR_INVALID_ARGUMENT);
    }
    bool expects = !w->modes && w->expected;
    if (w->modes)
        for (size_t k = 0; k < total_cells; ++k) {
            if (w->modes[k] > KILN_BUILD_CELL_EXPECT) return finish(KILN_ERR_INVALID_ARGUMENT);
            expects |= w->modes[k] == KILN_BUILD_CELL_EXPECT;
        }
    if (expects && !w->expected) return finish(KILN_ERR_INVALID_ARGUMENT);
    if (!F.write || !regions_lifecycle_safe() || (!transient && !game_save && !F.persist)) return finish(KILN_ERR_UNAVAILABLE);
    const VoxelWorld* v = vox();
    if (!v || !world_running()) return finish(KILN_ERR_UNAVAILABLE);

    // ---- read and set, block by block, up to the first block that is not loaded ----
    std::vector<KilnVoxel> own_before;
    KilnVoxel* old = w->before;
    if (!old) {
        own_before.resize(total_cells);
        old = own_before.data();
    }
    std::vector<KilnVoxel> cur(total_cells);
    std::vector<uint8_t> addressed(total_cells, 0);  // the cells this call sets (the transient journal's input)
    std::vector<uint8_t> dirty(n, 0);
    std::vector<std::array<KilnVec3, 2>> changed(n);     // each dirty block's changed cells, metres
    std::vector<uint32_t> block_changed(n, 0), block_kept(n, 0);
    size_t ready = n;
    for (size_t i = 0; i < n; ++i) {
        const int32_t* o = w->origins + 3 * i;
        const size_t offset = i * kBlockCells;
        // Unloaded writes may bypass streaming, but a compare needs the live value.
        const auto* modes = w->modes ? w->modes + offset : nullptr;
        const bool compare = unloaded && expects && (!modes || std::find(modes, modes + kBlockCells, KILN_BUILD_CELL_EXPECT) != modes + kBlockCells);
        const bool needs_ready = !unloaded || compare;
        if (needs_ready && !vox_ready_box(*v, o, kBlockDims, true)) {
            ready = i;  // asked for; the blocks before it go now
            r.flags |= KILN_BUILD_R_NOT_LOADED;
            break;
        }
        KilnVoxel* ob = old + offset;
        const KilnResult rc = vox_read(o, kBlockDims, ob, kBlockCells);
        if (rc == KILN_ERR_UNAVAILABLE && needs_ready) {
            vox_ready_box(*v, o, kBlockDims, true);
            ready = i;
            r.flags |= KILN_BUILD_R_NOT_LOADED;
            break;
        }
        if (rc != KILN_OK && rc != KILN_ERR_UNAVAILABLE) return finish(rc);  // a read fault: nothing written
        KilnVoxel* cb = cur.data() + offset;
        std::memcpy(cb, ob, kBlockCells * sizeof(KilnVoxel));
        uint32_t lo[3] = {kBlock, kBlock, kBlock}, hi[3] = {0, 0, 0};
        for (uint32_t z = 0; z < kBlock; ++z)
            for (uint32_t y = 0; y < kBlock; ++y)
                for (uint32_t x = 0; x < kBlock; ++x) {
                    const size_t k = (static_cast<size_t>(z) * kBlock + y) * kBlock + x, at = offset + k;
                    const uint8_t mode = w->modes ? w->modes[at] : w->expected ? KILN_BUILD_CELL_EXPECT : KILN_BUILD_CELL_WRITE;
                    if (mode == KILN_BUILD_CELL_LEAVE) continue;
                    const KilnVoxel nv = w->cells[at];
                    if (mode == KILN_BUILD_CELL_EXPECT && ob[k] != w->expected[at]) {
                        if (ob[k] != nv) ++block_kept[i];  // changed since the caller read it: the later change stays
                        continue;
                    }
                    addressed[at] = 1;
                    if (ob[k] == nv) continue;
                    cb[k] = nv;
                    ++block_changed[i];
                    dirty[i] = 1;
                    lo[0] = std::min(lo[0], x), lo[1] = std::min(lo[1], y), lo[2] = std::min(lo[2], z);
                    hi[0] = std::max(hi[0], x + 1), hi[1] = std::max(hi[1], y + 1), hi[2] = std::max(hi[2], z + 1);
                }
        if (dirty[i])
            changed[i] = {KilnVec3{cell_lo(*v, 0, o[0] + static_cast<int32_t>(lo[0])), cell_lo(*v, 1, o[1] + static_cast<int32_t>(lo[1])),
                                   cell_lo(*v, 2, o[2] + static_cast<int32_t>(lo[2]))},
                          KilnVec3{cell_lo(*v, 0, o[0] + static_cast<int32_t>(hi[0])), cell_lo(*v, 1, o[1] + static_cast<int32_t>(hi[1])),
                                   cell_lo(*v, 2, o[2] + static_cast<int32_t>(hi[2]))}};
    }

    // ---- policy, on the changed cells of every block, before anything commits (a refusal writes nothing) ----
    std::vector<size_t> to_commit;
    std::vector<std::array<KilnVec3, 2>> boxes;
    for (size_t i = 0; i < ready; ++i)
        if (dirty[i]) to_commit.push_back(i), boxes.push_back(changed[i]);
    if ((w->flags & KILN_BUILD_F_RESPECT_ZONES) && !to_commit.empty()) {
        // the box round all of them first: an edit away from every zone asks once, not once a block
        KilnVec3 lo = boxes[0][0], hi = boxes[0][1];
        for (const auto& b : boxes) {
            lo = {std::min(lo.x, b[0].x), std::min(lo.y, b[0].y), std::min(lo.z, b[0].z)};
            hi = {std::max(hi.x, b[1].x), std::max(hi.y, b[1].y), std::max(hi.z, b[1].z)};
        }
        if (zone_denies_box(w->actor, lo, hi, zone_action)) {
            for (size_t j = 0; j < to_commit.size(); ++j)
                if (const uint32_t zone = zone_denies_box(w->actor, boxes[j][0], boxes[j][1], zone_action)) {
                    r.flags = KILN_BUILD_R_ZONE;
                    r.zone = zone;
                    r.at = static_cast<uint32_t>(to_commit[j]);
                    return finish(KILN_ERR_REVOKED);
                }
            set_detail("");  // the box round them all may have been too intricate to check; no block was
        }
    }
    if (!(w->flags & KILN_BUILD_F_IN_BASES) && !to_commit.empty()) {
        KilnEntity altar = 0;
        const size_t j = first_touching_base(boxes, &altar);
        if (j < boxes.size()) {
            r.flags = KILN_BUILD_R_BASE;
            r.zone = altar;
            r.at = static_cast<uint32_t>(to_commit[j]);
            return finish(KILN_ERR_REVOKED);
        }
    }

    // ---- the transient journal, on disk BEFORE the commits, or no commit (as write) ----
    std::vector<std::array<int32_t, 3>> origins(ready);
    for (size_t i = 0; i < ready; ++i) origins[i] = {w->origins[3 * i], w->origins[3 * i + 1], w->origins[3 * i + 2]};
    std::vector<std::array<int32_t, 3>> committed;
    committed.reserve(to_commit.size());
    std::vector<KilnVoxel> back(kBlockCells);
    if (ready > 0) {
        const KilnResult rc = transient ? transient_note_before_blocks(origins, old, cur.data(), addressed.data())
                                        : transient_kept_before_blocks(origins, addressed.data());
        if (rc != KILN_OK) {
            r.flags = 0;
            return finish(rc);
        }
    }

    // ---- commit each changed block once ----
    const auto t0 = std::chrono::steady_clock::now();
    size_t faulted = SIZE_MAX;
    for (size_t i : to_commit) {
        if (!vox_commit_block(*v, w->origins + 3 * i, cur.data() + i * kBlockCells)) {
            KB_E("write_blocks: the voxel writer faulted at block %d,%d,%d after %zu block(s); voxel writes are off",
                 w->origins[3 * i], w->origins[3 * i + 1], w->origins[3 * i + 2], committed.size());
            faulted = i;
            break;
        }
        committed.push_back(origins[i]);
    }
    r.milliseconds = ms_since(t0);
    r.blocks_written = static_cast<uint32_t>(committed.size());
    if (faulted != SIZE_MAX) {
        // Restore the transient journal states of blocks the writer never reached. A faulted transient block can
        // have landed in part, so leave its prepared restoration record for the next start.
        origins.erase(origins.begin(), origins.begin() + faulted + (transient ? 1 : 0));
        try { transient_write_failed(origins); }
        catch (...) { KB_E("write_blocks: could not restore the journal for the uncommitted blocks"); }
    }
    const size_t done = faulted == SIZE_MAX ? ready : faulted;
    if (!committed.empty()) r.flags |= KILN_BUILD_R_CHANGED;

    bool keep_failed = false;
    if (!committed.empty() && !transient && !game_save) {
        try {
            regions_keep_blocks(committed, kBlock);  // once for the call
            r.flags |= KILN_BUILD_R_KEPT;
        } catch (...) {
            KB_E("write_blocks: could not keep save regions for %zu committed blocks", committed.size());
            keep_failed = true;
        }
    }

    // ---- read back ----
    bool verified = true;
    for (size_t i = 0; i < done; ++i) {
        KilnVoxel* after = w->after ? w->after + i * kBlockCells : nullptr;
        if (!dirty[i]) {
            if (after) std::memcpy(after, old + i * kBlockCells, kBlockCells * sizeof(KilnVoxel));
            continue;
        }
        KilnVoxel* into = after ? after : back.data();
        const KilnVoxel* wanted = cur.data() + i * kBlockCells;
        const bool read = vox_read(w->origins + 3 * i, kBlockDims, into, kBlockCells) == KILN_OK;
        if (!read || std::memcmp(into, wanted, kBlockCells * sizeof(KilnVoxel)) != 0) {
            verified = false;
            KB_W("write_blocks: block %d,%d,%d did not read back as written", w->origins[3 * i], w->origins[3 * i + 1],
                 w->origins[3 * i + 2]);
            if (read) {
                const KilnVoxel* was = old + i * kBlockCells;
                block_changed[i] = 0;
                for (size_t k = 0; k < kBlockCells; ++k) block_changed[i] += into[k] != was[k];
            } else if (after) {
                // Compare on reversal against the intended cells when there was no reliable observation.
                std::memcpy(after, wanted, kBlockCells * sizeof(KilnVoxel));
            }
        }
    }
    if (verified) r.flags |= KILN_BUILD_R_VERIFIED;
    r.done = static_cast<uint32_t>(done);
    // the cells of the blocks done (a faulted block's are not counted, as write does not count a faulted write's)
    for (size_t i = 0; i < done; ++i) r.cells_changed += block_changed[i], r.cells_kept += block_kept[i];
    if (!committed.empty()) {
        S.writes.fetch_add(1, std::memory_order_relaxed);
        S.cells_written.fetch_add(r.cells_changed, std::memory_order_relaxed);
        S.blocks_written.fetch_add(committed.size(), std::memory_order_relaxed);
    }
    if (faulted != SIZE_MAX) {
        r.flags &= ~KILN_BUILD_R_NOT_LOADED;
        r.at = static_cast<uint32_t>(faulted);
        return finish(KILN_ERR_INTERNAL);
    }
    return finish(keep_failed ? KILN_ERR_INTERNAL : KILN_OK);
}

}  // namespace kb
