// SPDX-License-Identifier: MIT
// kiln.skills look (kiln#328): boot-time near-memory reservation and row-buffer allocation for skills.labels.
// Standard C++ only (no <windows.h>): look.cpp plugs in kc::nearmem::WinSpace; tests/test_look.cpp plugs in a simulated
// address space to replay Windows 11 and Wine layouts on the host.
#pragma once

#include <algorithm>
#include <climits>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <optional>
#include <utility>

#include "../content/nearmem.h"

namespace kiln::skills::look {

constexpr size_t kMinLabelRows = 64;

// Lightweight near-memory layout for skills.labels:
//   - skills.labels writes a single BlobArray copy of UiSkillTreeClassHint rows (typically 64 * 36 = 2304 B).
//   - Reserves 1 MiB virtual-address arenas at boot (0 bytes committed until a mod actually modifies labels) and
//     commits 64 KiB at a time on first use.
//   - Use the gap above Wine's 490 MiB mapping at 0x50030000, below both of content's first two 128 MiB
//     candidates. 0x77F00000 would occupy the tail of content's fallback at 0x70000000.
//   - High ladder tracks the OS allocation front (same floor, gap, stride and span as kiln.content) so the client's
//     FbUiBundle stays within signed 32-bit self-relative reach even when the game and kiln.content fill the
//     surrounding 4 GB window before the SKILLS page first opens.
inline kc::nearmem::Config label_near_config() {
    kc::nearmem::Config cfg;
    cfg.chunk = 0x10000;        // 64 KiB committed per chunk on first use
    cfg.arena_found = 0x10000;  // 64 KiB minimum hole for boot gap spares and fallback scans
    cfg.low_size = 0x100000;    // 1 MiB VA reserved (0 committed; nearmem logs "1 MB")
    cfg.low_at = {0x6FF00000, 0x6FE00000, 0x6FD00000, 0x6FC00000, 0x6FB00000};
    cfg.ladder_size = 0x100000;  // 1 MiB VA per rung (7 MiB total across 24 GiB, 0 committed)
    return cfg;
}

// True when `buf` is non-null and its signed self-relative displacement from `header` fits in int32_t.
inline bool label_offset_in_reach(uintptr_t header, uintptr_t buf, int32_t* rel_out = nullptr) {
    if (!buf) return false;
    if (buf >= header) {
        const uintptr_t diff = buf - header;
        if (diff > static_cast<uintptr_t>(INT32_MAX)) return false;
        if (rel_out) *rel_out = static_cast<int32_t>(diff);
        return true;
    }
    const uintptr_t diff = header - buf;
    constexpr uintptr_t kMaxNeg = static_cast<uintptr_t>(INT32_MAX) + 1u;
    if (diff > kMaxNeg) return false;
    if (rel_out) *rel_out = diff == kMaxNeg ? INT32_MIN : -static_cast<int32_t>(diff);
    return true;
}

class LabelMemory {
public:
    using Release = std::function<void(uintptr_t)>;
    LabelMemory(kc::nearmem::Space& space, kc::nearmem::NearMemory::Log log, Release release)
        : space_(space), log_(std::move(log)), release_(std::move(release)) {}
    LabelMemory(const LabelMemory&) = delete;
    LabelMemory& operator=(const LabelMemory&) = delete;
    ~LabelMemory() { reset(); }

    // Idempotent boot reservation: sets aside VA-only arenas once before the game fills the address space.
    bool boot() {
        if (booted_) return false;
        booted_ = true;
        memory().boot();
        return true;
    }

    // Caller has closed admission and retired the last draw. Each arena (including spares and runtime
    // reservations) is a single reservation. Its chunks are committed subranges, never released separately.
    void reset() {
        if (!mem_) return;
        for (const auto& arena : mem_->arenas()) release_(arena.base);
        mem_.reset();
        booted_ = false;
    }

    bool booted() const { return booted_; }

    // Allocates room for at least max(rows, kMinLabelRows) rows of `row_size` bytes within signed 32-bit offset of
    // `header`. Returns 0 if allocation fails or lies out of signed 32-bit reach.
    uintptr_t alloc_rows(uintptr_t header, size_t rows, size_t row_size, size_t* cap_out = nullptr,
                         int32_t* rel_out = nullptr) {
        if (!header || !row_size) return 0;
        const size_t want = std::max(rows, kMinLabelRows);
        // A block larger than reach cannot fit on either side of the header. Bound the product before
        // NearMemory rounds up to 16 bytes and adds the chunk's used size.
        if (want > kc::nearmem::kReach / row_size) return 0;
        const uintptr_t b = memory().alloc(header, want * row_size);
        int32_t rel = 0;
        if (!label_offset_in_reach(header, b, &rel)) return 0;
        if (cap_out) *cap_out = want;
        if (rel_out) *rel_out = rel;
        return b;
    }

    const kc::nearmem::NearMemory& raw() { return memory(); }

private:
    kc::nearmem::NearMemory& memory() {
        if (!mem_) mem_.emplace(space_, label_near_config(), log_);
        return *mem_;
    }

    kc::nearmem::Space& space_;
    kc::nearmem::NearMemory::Log log_;
    Release release_;
    std::optional<kc::nearmem::NearMemory> mem_;
    bool booted_ = false;
};

}  // namespace kiln::skills::look
