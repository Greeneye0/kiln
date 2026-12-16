// SPDX-License-Identifier: MIT
// kiln.skills look (kiln#328): boot-time near-memory reservation and row-buffer allocation for skills.labels.
// Standard C++ only (no <windows.h>): look.cpp plugs in kc::nearmem::WinSpace; tests/test_look.cpp plugs in a simulated
// address space to replay Windows 11 and Wine layouts on the host.
#pragma once

#include <algorithm>
#include <climits>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <utility>

#include "../content/nearmem.h"

namespace kiln::skills::look {

constexpr size_t kMinLabelRows = 64;

// Lightweight near-memory layout for skills.labels:
//   - skills.labels writes a single BlobArray copy of UiSkillTreeClassHint rows (typically 64 * 36 = 2304 B).
//   - Reserves 1 MiB virtual-address arenas at boot (0 bytes committed until a mod actually modifies labels) and
//     commits 64 KiB at a time on first use.
//   - Low candidates sit directly below kiln.content's 128 MiB low addresses ({0x78000000, 0x70000000, ...}) so neither
//     service collides with the other or splits Wine's low-4 GB resource mapping regardless of load order.
//   - High ladder tracks the OS allocation front (same floor, gap, stride and span as kiln.content) so the client's
//     FbUiBundle stays within signed 32-bit self-relative reach even when the game and kiln.content fill the
//     surrounding 4 GB window before the SKILLS page first opens.
inline kc::nearmem::Config label_near_config() {
    kc::nearmem::Config cfg;
    cfg.chunk = 0x10000;        // 64 KiB committed per chunk on first use
    cfg.arena_found = 0x10000;  // 64 KiB minimum hole for boot gap spares and fallback scans
    cfg.low_size = 0x100000;    // 1 MiB VA reserved (0 committed; nearmem logs "1 MB")
    cfg.low_at = {0x77F00000, 0x6FF00000, 0x5FF00000, 0x4FF00000, 0x3FF00000};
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
    LabelMemory(kc::nearmem::Space& space, kc::nearmem::NearMemory::Log log,
                kc::nearmem::Config cfg = label_near_config())
        : space_(space),
          cfg_(std::move(cfg)),
          log_(std::move(log)),
          mem_(std::make_unique<kc::nearmem::NearMemory>(space_, cfg_, log_)) {}

    // Idempotent boot reservation: sets aside VA-only arenas once before the game fills the address space.
    bool boot() {
        if (booted_) return false;
        booted_ = true;
        mem_->boot();
        return true;
    }

    // Cleanly resets allocator state for re-init (host tests / lifecycle reset). Existing OS allocations are never
    // freed because redirected game headers may still point into them until process exit.
    void reset() {
        booted_ = false;
        mem_ = std::make_unique<kc::nearmem::NearMemory>(space_, cfg_, log_);
    }

    bool booted() const { return booted_; }

    // Allocates room for at least max(rows, kMinLabelRows) rows of `row_size` bytes within signed 32-bit offset of
    // `header`. Returns 0 if allocation fails or lies out of signed 32-bit reach.
    uintptr_t alloc_rows(uintptr_t header, size_t rows, size_t row_size, size_t* cap_out = nullptr,
                         int32_t* rel_out = nullptr) {
        if (!header || !row_size) return 0;
        const size_t want = std::max(rows, kMinLabelRows);
        if (want > SIZE_MAX / row_size) return 0;
        const uintptr_t b = mem_->alloc(header, want * row_size);
        int32_t rel = 0;
        if (!label_offset_in_reach(header, b, &rel)) return 0;
        if (cap_out) *cap_out = want;
        if (rel_out) *rel_out = rel;
        return b;
    }

    const kc::nearmem::NearMemory& raw() const { return *mem_; }
    kc::nearmem::NearMemory& raw() { return *mem_; }

private:
    kc::nearmem::Space& space_;
    kc::nearmem::Config cfg_;
    kc::nearmem::NearMemory::Log log_;
    std::unique_ptr<kc::nearmem::NearMemory> mem_;
    bool booted_ = false;
};

}  // namespace kiln::skills::look
