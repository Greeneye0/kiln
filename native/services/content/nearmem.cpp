// SPDX-License-Identifier: MIT
// kiln.content: the near-memory policy (nearmem.h). No operating-system call here: everything goes through Space.
#include "nearmem.h"

#include <algorithm>
#include <cstdio>

namespace kc::nearmem {

namespace {

uintptr_t dist(uintptr_t a, uintptr_t b) { return a > b ? a - b : b - a; }
uintptr_t align_down(uintptr_t v, uintptr_t a) { return v & ~(a - 1); }
uintptr_t align_up(uintptr_t v, uintptr_t a) {
    const uintptr_t r = v + (a - 1);
    return r < v ? align_down(~uintptr_t(0), a) : align_down(r, a);
}
uintptr_t end_of(const Region& r) {
    const uintptr_t e = r.base + r.size;
    return e < r.base ? ~uintptr_t(0) : e;
}

// Addresses the way the log prints a pointer (16 upper-case digits), sizes the way a person reads them.
std::string hex(uintptr_t v) {
    char b[24];
    std::snprintf(b, sizeof b, "%016llX", static_cast<unsigned long long>(v));
    return b;
}
std::string size_text(uint64_t n) {
    char b[32];
    if (n >= (1ull << 30)) std::snprintf(b, sizeof b, "%.2f GB", static_cast<double>(n) / (1ull << 30));
    else if (n >= (1ull << 20)) std::snprintf(b, sizeof b, "%.1f MB", static_cast<double>(n) / (1ull << 20));
    else std::snprintf(b, sizeof b, "%llu KB", static_cast<unsigned long long>((n + 1023) >> 10));
    return b;
}
std::string num(unsigned long long v) { return std::to_string(v); }

}  // namespace

NearMemory::NearMemory(Space& space, Config cfg, Log log) : space_(space), cfg_(std::move(cfg)), lim_(space.limits()), log_(std::move(log)) {}

void NearMemory::boot() {
    // 1. Wine: the first free of the fixed low addresses.
    for (const uintptr_t at : cfg_.low_at) {
        if (at < lim_.lowest) continue;
        if (const uintptr_t p = space_.reserve(at, cfg_.low_size)) {
            arenas_.push_back(Arena{p, cfg_.low_size, 0});
            break;
        }
    }
    if (arenas_.empty()) note(0, "near memory: no room for " + num(cfg_.low_size >> 20) + " MB at any of the fixed low addresses");
    else note(0, "near memory: " + num(cfg_.low_size >> 20) + " MB set aside at " + hex(arenas_.front().base));
    const bool has_low = !arenas_.empty();
    const uintptr_t low_base = has_low ? arenas_.front().base : 0;

    // 2. Above 4 GB, from the front of what the system hands out now. The game's data goes there in the order it
    // allocates it, so arenas spread over that range, each reserved before anything else can take the place, leave
    // every address of it with one in reach.
    // Under stock Wine 9.0 (and upstream Wine builds that keep the 31 MB top reserved area), small allocations land
    // inside 0x7FFFFE000000..0x7FFFFFFF0000 while larger blocks fall through to Linux mmap (top-down by default, or
    // bottom-up under legacy_va_layout=1). Probe large sizes so the ladder follows where big allocations actually go
    // without disturbing bottom-up allocators (Windows, Proton / GE-Proton Wine 11.0, Wine master).
    const uintptr_t gran = lim_.granularity;
    const uintptr_t floor = align_up(cfg_.ladder_floor, gran);
    const uintptr_t first = space_.front(gran);
    uintptr_t anchor = first;
    uintptr_t anchor_end = 0;
    uintptr_t p1 = 0;
    uintptr_t p3_sz = 0;
    bool downward = false;
    if (lim_.highest >= floor && cfg_.ladder_probe >= gran) {
        const uintptr_t p1_sz = align_up(cfg_.ladder_probe, gran);
        if (p1_sz && p1_sz <= (~uintptr_t(0) >> 2)) {
            const uintptr_t p2_sz = p1_sz * 2;
            p3_sz = p2_sz * 2;
            p1 = space_.front(p1_sz);
            const uintptr_t p2 = space_.front(p2_sz);
            if (p1 && p2 && p2 < p1 && p2 >= floor) {
                const uintptr_t p3 = space_.front(p3_sz);
                if (p3 && p3 < p2 && p3 >= floor) {
                    downward = true;
                    anchor = p3;
                    anchor_end = p3 + p3_sz;
                } else if (!p3 && p1 + p1_sz == p2 + p2_sz) {
                    downward = true;
                    anchor = p2;
                    anchor_end = p2 + p2_sz;
                } else if (p2 < first) {
                    anchor = p2;
                }
            } else if (p1 && p1 < first && p1 >= floor) {
                anchor = p1;
            }
        }
    }

    uintptr_t start = 0;
    if (downward) {
        const uintptr_t gap_sz = align_up(cfg_.ladder_gap, gran);
        const uintptr_t big = gap_sz > p3_sz ? space_.front(gap_sz) : 0;
        const uintptr_t ceiling = (big && big >= floor && big + gap_sz > big && big + gap_sz <= anchor_end)
                                      ? big + gap_sz
                                      : anchor_end;
        if (ceiling >= floor + cfg_.ladder_size) {
            start = align_down(ceiling - cfg_.ladder_size, gran);
            if (start > lim_.highest) start = align_down(lim_.highest, gran);
        } else {
            start = align_down(anchor, gran);
        }
    } else {
        if (anchor != first && cfg_.ladder_gap > cfg_.ladder_probe) {
            const uintptr_t big = space_.front(align_up(cfg_.ladder_gap, gran));
            if (big && big >= floor && (!first || big < first)) anchor = big;
        }
        const uintptr_t from = std::max(align_up(anchor, gran), floor);
        const uintptr_t gap = first_gap(from, cfg_.ladder_gap);  // something big below (the runtime's reservations) pushes the game's data past it
        start = gap ? gap : from;
    }

    std::string where;
    size_t made = 0;
    const size_t ladder_begin = arenas_.size();
    std::vector<uintptr_t> missed;
    for (uintptr_t i = 0; i * cfg_.ladder_stride <= cfg_.ladder_span; ++i) {
        const uintptr_t step = i * cfg_.ladder_stride;
        uintptr_t at = 0;
        if (downward) {
            if (start < floor || step > start - floor) break;
            at = start - step;
        } else {
            at = start + step;
            if (at < start) break;
        }
        if (at > lim_.highest || !cfg_.ladder_size || cfg_.ladder_size - 1 > lim_.highest - at) break;
        const size_t before = made;
        // taken already (the system's own allocation, a module): the next free spot, a little further along
        for (uintptr_t k = 0; k < 4; ++k) {
            const uintptr_t shift = k * cfg_.ladder_size;
            uintptr_t try_at = 0;
            if (downward) {
                if (shift > at - floor) break;
                try_at = at - shift;
            } else {
                try_at = at + shift;
                if (try_at < at) break;
            }
            if (try_at > lim_.highest || cfg_.ladder_size - 1 > lim_.highest - try_at) break;
            if (const uintptr_t p = space_.reserve(try_at, cfg_.ladder_size)) {
                arenas_.push_back(Arena{p, cfg_.ladder_size, 0});
                where += (where.empty() ? "" : ", ") + hex(p);
                ++made;
                break;
            }
        }
        if (made == before) missed.push_back(at);
    }
    if (made) {
        if (downward)
            note(0, "near memory: " + num(made) + " arena(s) of " + num(cfg_.ladder_size >> 20) + " MB set aside above 4 GB, downward from " + hex(start) +
                        " (large allocations start at " + hex(anchor) + ", small at " + hex(first) + "): " + where);
        else if (anchor != first)
            note(0, "near memory: " + num(made) + " arena(s) of " + num(cfg_.ladder_size >> 20) + " MB set aside above 4 GB, from " + hex(start) +
                        " (large allocations start at " + hex(anchor) + ", small at " + hex(first) + "): " + where);
        else
            note(0, "near memory: " + num(made) + " arena(s) of " + num(cfg_.ladder_size >> 20) + " MB set aside above 4 GB, from " + hex(start) +
                        " (the system's next allocation would go to " + hex(first) + "): " + where);
    } else if (lim_.highest < floor) {
        note(0, "near memory: no room for the arenas above 4 GB (from " + hex(start) + ")");
    }

    // 3. Keep the main ladder's placement, then cover gaps below the first high arena and at any missed rung before
    // the game fills the holes. Reserve address space only (no committed pages). Prefer 2-16 MiB and fall back to
    // 1 MiB when fragmented space has no 2 MiB run (1 MiB still holds the buff mirror and header). Leave a 16 MiB
    // overlap margin so a chunk near an arena's edge stays within reach, and bridge the remaining side if a large
    // reservation pushes a spare past that margin or straddles the missed rung.
    const uintptr_t spare_min = std::min<uintptr_t>(cfg_.arena_found, 1u << 20);
    const uintptr_t max_gap = 2 * cfg_.reach - std::min<uintptr_t>(cfg_.reach, 16u << 20);
    const auto place_spare = [&](uintptr_t target, uintptr_t window) -> uintptr_t {
        if (target < lim_.lowest || target > lim_.highest) return 0;
        Scan scan;
        uintptr_t p = 0, n = 0;
        bool ok = find(target, cfg_.arena_found, 16u << 20, window, cfg_.optional_budget, &scan, &p, &n);
        if (!ok && spare_min < cfg_.arena_found)
            ok = find(target, spare_min, 16u << 20, window, cfg_.optional_budget, &scan, &p, &n);
        if (ok) {
            arenas_.push_back(Arena{p, n, 0});
            note(0, "near memory: " + size_text(n) + " set aside at " + hex(p) + " for the gap near " + hex(target));
            return p;
        }
        note(0, "near memory: no spare arena for the gap near " + hex(target));
        return 0;
    };
    const auto bridge_pair = [&](uintptr_t lo, uintptr_t hi) {
        if (hi <= lo || hi - lo < max_gap) return;
        place_spare(align_down(lo + (hi - lo) / 2, gran), cfg_.near_reach);
    };

    if (made && !downward) {
        const uintptr_t first_high = arenas_[ladder_begin].base;
        if (first_high <= lim_.highest && first_high > cfg_.ladder_stride + lim_.lowest) {
            if (!has_low || (first_high > low_base && first_high - low_base >= max_gap)) {
                const uintptr_t target = has_low && first_high - low_base < 2 * max_gap
                                             ? align_down(low_base + (first_high - low_base) / 2, gran)
                                             : first_high - cfg_.ladder_stride;
                if (const uintptr_t p = place_spare(target, cfg_.near_reach)) {
                    if (p < first_high && first_high - p >= max_gap) bridge_pair(p, first_high);
                    if (has_low && p > low_base && p - low_base >= max_gap && first_high - low_base < 2 * max_gap)
                        bridge_pair(low_base, p);
                } else if (first_high > cfg_.near_reach + lim_.lowest) {
                    const uintptr_t half = cfg_.near_reach / 2;
                    const uintptr_t upper = target + cfg_.near_reach + half;
                    if (upper > target && upper < first_high) place_spare(upper, half);
                }
            }
        }
    } else if (made && downward) {
        const uintptr_t highest_rung = arenas_[ladder_begin].base;
        if (p1 && p1 > highest_rung && p1 - highest_rung >= cfg_.reach - std::min(cfg_.reach, cfg_.ladder_size) &&
            highest_rung <= lim_.highest && lim_.highest - highest_rung >= cfg_.ladder_stride) {
            place_spare(highest_rung + cfg_.ladder_stride, cfg_.near_reach);
        }
    }
    const size_t ladder_end = ladder_begin + made;
    for (uintptr_t at : missed) {
        uintptr_t prev = 0, next = 0;
        for (size_t i = ladder_begin; i < ladder_end; ++i) {
            const uintptr_t b = arenas_[i].base;
            if (b < at && (!prev || b > prev)) prev = b;
            if (b > at && (!next || b < next)) next = b;
        }
        if (const uintptr_t p = place_spare(at, cfg_.near_reach)) {
            if (prev && p > prev && p - prev >= max_gap) bridge_pair(prev, p);
            if (next && next > p && next - p >= max_gap) bridge_pair(p, next);
        } else {
            const uintptr_t half = cfg_.near_reach / 2;
            const uintptr_t span = cfg_.near_reach + half;
            if (at > span + lim_.lowest) place_spare(at - span, half);
            if (at <= lim_.highest && lim_.highest - at >= span) place_spare(at + span, half);
        }
    }
    if (lim_.highest >= floor && arenas_.size() == ladder_begin) {
        note(1, "near memory: could not place any arena above 4 GB (tried from " + hex(start) + "; small allocations at " + hex(first) +
                    (anchor && anchor != first ? ", large at " + hex(anchor) : "") + "): mods may run out of near memory");
    }
}

// The first free run of at least `size` bytes at or above `from` (0: none found in a few thousand regions).
uintptr_t NearMemory::first_gap(uintptr_t from, uintptr_t size) {
    uintptr_t at = from;
    for (uint32_t i = 0; i < 8192 && at < lim_.highest; ++i) {
        Region r;
        if (!space_.query(at, &r) || r.size == 0) break;
        const uintptr_t end = end_of(r);
        if (r.free) {
            const uintptr_t s = align_up(std::max(r.base, from), lim_.granularity);
            if (end > s && end - s >= size) return s;
        }
        if (end <= at) break;
        at = end;
    }
    return 0;
}

uintptr_t NearMemory::take(Chunk& c, size_t n) {
    const uintptr_t p = c.base + c.used;
    c.used += n;
    return p;
}

// Room kept back in an arena for requests larger than a chunk (e.g. the 832 KB buff mirror and lengthened lists) so
// small requests use 64 KB scraps or earlier chunks instead of starving big allocations.
uintptr_t NearMemory::large_reserve_of(uintptr_t arena_size) const {
    const uintptr_t gran = lim_.granularity;
    const uintptr_t base = align_down(std::min(cfg_.large_reserve, 4 * cfg_.chunk), gran);
    if (!base || arena_size < base) return 0;
    if (arena_size >= 32 * (1ull << 20) && arena_size >= 4 * base + cfg_.chunk) return 4 * base;
    if (arena_size >= 8 * (1ull << 20) && arena_size >= 2 * base + cfg_.chunk) return 2 * base;
    if (arena_size >= base + cfg_.chunk) return base;
    const uintptr_t small = align_down(std::min(arena_size / 8, cfg_.chunk), gran);
    return arena_size > small ? align_down(arena_size - small, gran) : 0;
}

// A new chunk from the nearest arena that has the room and whose chunk is in reach. Unless `allow_reserved` is set
// (last resort when nothing else in reach can serve), keeps `large_reserve_of` back for requests larger than a chunk.
bool NearMemory::from_arena(uintptr_t target, size_t n, uintptr_t window, bool allow_reserved, uintptr_t* at, uintptr_t* size, bool* commit_failed) {
    const uintptr_t gran = lim_.granularity;
    const uintptr_t need = align_up(n, gran);
    const uintptr_t wanted = std::max<uintptr_t>(cfg_.chunk, need);
    const bool large = need > cfg_.chunk;
    Arena* best = nullptr;
    uintptr_t best_d = 0, best_size = 0;
    for (Arena& a : arenas_) {
        const uintptr_t room = a.size - a.used;
        const uintptr_t keep = (large || allow_reserved || room <= cfg_.chunk) ? 0 : large_reserve_of(a.size);
        const uintptr_t usable = room > keep ? room - keep : 0;
        if (usable < n) continue;
        const uintptr_t sz = std::min(wanted, usable);
        const uintptr_t from = a.base + a.used;
        const uintptr_t d = std::max(dist(from, target), dist(from + sz, target));
        if (d < window && (!best || d < best_d)) {
            best = &a;
            best_d = d;
            best_size = sz;
        }
    }
    if (!best) return false;
    const uintptr_t from = best->base + best->used;
    if (!space_.commit(from, best_size)) {
        *commit_failed = true;
        return false;
    }
    best->used += best_size;
    *at = from;
    *size = best_size;
    return true;
}

// Walks the window around `target`, the side whose walk is nearer to the target first, for the first free run that
// holds `need` bytes; reserves up to `want` of it.
// Upward the walk is a query at the end of each run, which is where the next one starts. Downward it cannot be: under
// Wine a query reports the page it was asked about as the run's start, so a step down would crawl a page at a time
// through a free run. So the part below the target is walked in blocks (cfg_.scan_block), each upward from its start, the
// block nearest the target first; the allocation a used run belongs to is skipped whole.
bool NearMemory::find(uintptr_t target, uintptr_t need, uintptr_t want, uintptr_t window, uint32_t budget, Scan* sc, uintptr_t* at_out, uintptr_t* len_out) {
    const uintptr_t gran = lim_.granularity;
    *sc = Scan{};
    sc->target = target;
    sc->need = need;
    const auto [lo, hi] = window_around(target, window, lim_);
    sc->lo = lo;
    sc->hi = hi;
    const uint64_t t0 = space_.now_us();
    Side& up = sc->up;
    Side& down = sc->down;
    uintptr_t up_at = target;    // the next address to query upward
    uintptr_t down_hi = target;  // what lies at or above it, down to the target, has been walked
    up.reached = down.reached = target;
    bool up_live = target < hi, down_live = target > lo;
    if (!up_live) up.stop = Side::Edge;
    if (!down_live) down.stop = Side::Edge;
    const auto done = [&](Side& s, bool& live, Side::Stop why, uintptr_t at) {
        s.stop = why;
        s.reached = at;
        live = false;
    };

    // The part of the free run [from, to) that is usable (clamped to the window and the side of the target, aligned);
    // true when it holds a block of `need`.
    const auto usable = [&](uintptr_t from, uintptr_t to, bool upward, uintptr_t* s_out, uintptr_t* e_out) {
        const uintptr_t s = upward ? align_up(std::max(from, target), gran) : align_up(std::max(from, lo), gran);
        const uintptr_t e = upward ? align_down(std::min(to, hi), gran) : align_down(std::min(to, target), gran);
        if (e <= s) return false;
        if (e - s > sc->largest) {
            sc->largest = e - s;
            sc->largest_at = s;
        }
        *s_out = s;
        *e_out = e;
        return e - s >= need;
    };
    // Reserves up to `want` of the usable part [s, e), at the end nearest the target or, where the system refuses that, at
    // one of up to 15 places further in: under Wine a query calls memory free that Linux itself has mapped (Wine knows
    // only its own), so a refusal says nothing about the rest of the run. False when all of them are refused.
    uint32_t spare_tries = 512;  // of a whole scan
    const auto reserve_in = [&](uintptr_t s, uintptr_t e, bool upward) {
        const uintptr_t len = std::min(std::max(want, need), e - s);
        const uintptr_t step = std::max(align_up((e - s - len) / 15, gran), gran);
        for (uintptr_t off = 0; off <= e - s - len; off += step) {
            if (off && !spare_tries) break;
            if (off) --spare_tries;
            const uintptr_t at = upward ? s + off : e - len - off;
            if (!space_.reserve(at, len)) continue;
            *at_out = at;
            *len_out = len;
            return true;
        }
        ++sc->refused;
        return false;
    };

    while (up_live || down_live) {
        const uintptr_t down_far = down_hi - lo > cfg_.scan_block ? align_down(down_hi - cfg_.scan_block, gran) : lo;
        const bool go_up = up_live && (!down_live || up_at - target <= target - down_far);
        if (go_up) {
            if (up.regions >= budget) {
                done(up, up_live, Side::Budget, up_at);
                continue;
            }
            Region r;
            if (!space_.query(up_at, &r)) {
                done(up, up_live, Side::Limit, up_at);
                continue;
            }
            ++up.regions;
            if (r.free) ++up.free_regions;
            const uintptr_t end = end_of(r);
            if (r.size == 0 || end <= up_at) {  // a system that does not move on: stop rather than spin
                done(up, up_live, Side::Stuck, up_at);
                continue;
            }
            uintptr_t s, e;
            if (r.free && usable(r.base, end, true, &s, &e) && reserve_in(s, e, true)) {
                up.stop = Side::Fit;
                sc->us = space_.now_us() - t0;
                return true;
            }
            up_at = end;
            up.reached = end;
            if (up_at >= hi) done(up, up_live, Side::Edge, end);
            continue;
        }
        // the next block below
        const uintptr_t bs = down_far;
        uintptr_t at = bs, next_hi = bs;
        bool first = true;
        std::vector<std::pair<uintptr_t, uintptr_t>> fits;  // runs of the block that hold the block, nearest the start first
        while (at < down_hi) {
            if (down.regions >= budget) {
                done(down, down_live, Side::Budget, at);
                break;
            }
            Region r;
            if (!space_.query(at, &r)) {
                done(down, down_live, Side::Limit, at);
                break;
            }
            ++down.regions;
            if (r.free) ++down.free_regions;
            const uintptr_t end = end_of(r);
            if (r.size == 0 || end <= at) {
                done(down, down_live, Side::Stuck, at);
                break;
            }
            if (first) {  // what lies below the block's start of the run or the allocation that holds it is walked already or used
                first = false;
                if (r.free) next_hi = std::max(std::min(r.base, bs), lo);
                else if (r.alloc_base && r.alloc_base < bs) next_hi = std::max(r.alloc_base, lo);
            }
            uintptr_t s, e;
            if (r.free && usable(r.base, end, false, &s, &e)) fits.emplace_back(s, e);
            at = end;
        }
        for (size_t i = fits.size(); i-- > 0;)
            if (reserve_in(fits[i].first, fits[i].second, false)) {
                down.stop = Side::Fit;
                sc->us = space_.now_us() - t0;
                return true;
            }
        if (!down_live) continue;  // stopped inside the block
        down_hi = next_hi;
        down.reached = down_hi;
        if (down_hi <= lo) done(down, down_live, Side::Edge, lo);
    }
    sc->us = space_.now_us() - t0;
    return false;
}

// Looks for an arena around the target. A scan that found nothing is not repeated for the neighbourhood (a pack with
// hundreds of definitions on one base would walk the window for each) until `refusal_us` has passed.
bool NearMemory::new_arena(uintptr_t target, uintptr_t need, uintptr_t window, bool optional) {
    // A scan walks the whole window, so one for a target within 64 MB has the same window but for its edges: its refusal
    // is the neighbourhood's.
    const uintptr_t bucket = target >> 26;
    const uint64_t now = space_.now_us();
    scan_reported_ = false;
    for (const Refusal& r : refusals_)
        if (r.bucket == bucket && r.window == window && now - r.at_us < cfg_.refusal_us) {
            const bool whole = (r.scan.up.stop == Side::Edge || r.scan.up.stop == Side::Limit) &&
                               (r.scan.down.stop == Side::Edge || r.scan.down.stop == Side::Limit) && r.scan.refused == 0;
            if (need >= r.need || (whole && r.scan.largest < need)) {
                ++refused_total_;
                scan_ = r.scan;
                scan_reported_ = r.reported;
                return false;
            }
        }
    uintptr_t at = 0, len = 0;
    ++scans_;
    if (find(target, need, std::max<uintptr_t>(cfg_.arena_found, need), window, optional ? cfg_.optional_budget : cfg_.scan_budget, &scan_, &at, &len)) {
        arenas_.push_back(Arena{at, len, 0});
        note(0, "near memory: " + size_text(len) + " set aside at " + hex(at) + " for target " + hex(target) + " (walked " + num(scan_.up.regions + scan_.down.regions) +
                    " regions in " + num((scan_.us + 500) / 1000) + " ms)");
        return true;
    }
    refusals_.erase(std::remove_if(refusals_.begin(), refusals_.end(),
                                   [&](const Refusal& r) { return now - r.at_us >= cfg_.refusal_us || (r.bucket == bucket && r.window == window); }),
                    refusals_.end());
    if (refusals_.size() >= 64) refusals_.erase(refusals_.begin());
    refusals_.push_back(Refusal{bucket, need, window, now, scan_, false});
    return false;
}

uintptr_t NearMemory::alloc(uintptr_t target, size_t n) {
    n = (n + 15) & ~size_t(15);
    // Free address space near a resource can be scarce: under Wine the low 4 GB are nearly full. So a target uses the nearest chunk with room, or, when that is far off, a new
    // chunk nearer than it: what a far target leaves free stays for those that can reach nothing else.
    Chunk* nearest = nullptr;
    uintptr_t nearest_d = 0;
    for (Chunk& c : chunks_) {
        if (c.used + n > c.size) continue;
        const uintptr_t from = c.base + c.used;
        const uintptr_t d = std::max(dist(from, target), dist(from + n, target));
        if (d < cfg_.reach && (!nearest || d < nearest_d)) {
            nearest = &c;
            nearest_d = d;
        }
    }
    if (nearest && nearest_d < cfg_.near_reach) return take(*nearest, n);
    const uintptr_t window = nearest ? cfg_.near_reach : cfg_.reach;
    const uintptr_t need = align_up(n, lim_.granularity);
    uintptr_t base = 0, size = 0;
    bool commit_failed = false;
    bool found = from_arena(target, n, window, false, &base, &size, &commit_failed);
    bool scanned = false;
    if (!found && !commit_failed) {
        scanned = true;
        if (new_arena(target, need, window, nearest != nullptr)) {
            found = from_arena(target, n, window, false, &base, &size, &commit_failed);
            if (!found && !commit_failed) found = from_arena(target, n, window, true, &base, &size, &commit_failed);
        }
    }
    if (found) {
        chunks_.push_back(Chunk{base, n, size});
        note(0, "near memory: chunk " + num(chunks_.size()) + " at " + hex(base) + ", " + num(size / 1024) + " KB, for target " + hex(target));
        return base;
    }
    if (nearest) return take(*nearest, n);
    // Last resort: nothing unreserved, no free hole in the window, and no farther chunk could serve. Take from an
    // arena's kept large-block room rather than fail a small request.
    if (!commit_failed && from_arena(target, n, cfg_.reach, true, &base, &size, &commit_failed)) {
        chunks_.push_back(Chunk{base, n, size});
        note(0, "near memory: chunk " + num(chunks_.size()) + " at " + hex(base) + ", " + num(size / 1024) + " KB, for target " + hex(target));
        return base;
    }
    // Nothing: say what was seen, once for a neighbourhood (the caller's own line names each definition that goes without).
    if (!scanned) note(1, failure_text(target, n, window, nullptr, commit_failed));
    else if (!scan_reported_) {
        note(1, failure_text(target, n, window, &scan_, commit_failed));
        const uintptr_t bucket = target >> 26;
        for (Refusal& r : refusals_)
            if (r.bucket == bucket && r.window == window) r.reported = true;
    }
    return 0;
}

void NearMemory::add(uintptr_t base, size_t size) {
    const uintptr_t at = (base + 15) & ~uintptr_t(15);
    if (at - base >= size) return;
    chunks_.push_back(Chunk{at, 0, size - (at - base)});
}

std::string NearMemory::report() const {
    uintptr_t reserved = 0, used = 0, arena_size = 0, arena_used = 0;
    for (const Chunk& c : chunks_) reserved += c.size, used += c.used;
    for (const Arena& a : arenas_) arena_size += a.size, arena_used += a.used;
    std::string s = num(chunks_.size()) + " chunks, " + num(used / 1024) + " of " + num(reserved / 1024) + " KB used, " + num(arena_used >> 20) + " of " + num(arena_size >> 20) +
                    " MB set aside taken (" + num(arenas_.size()) + " arenas)";
    if (scans_ || refused_total_) s += ", " + num(scans_) + " scans, " + num(refused_total_) + " refused without one";
    return s;
}

// The failure line. What a person needs to tell "no room" from "did not look far enough": the target, the window, how
// many regions each side saw and why each side stopped, the largest free run and why it did not fit, and the arenas.
std::string NearMemory::failure_text(uintptr_t target, size_t n, uintptr_t window, const Scan* sp, bool commit_failed) const {
    std::string t = "near memory: nothing free within 2 GB of " + hex(target) + " for " + num(n) + " bytes (" + num(chunks_.size()) + " chunks)";
    if (sp) {
        const Scan& s = *sp;
        t += ": window " + hex(s.lo) + " to " + hex(s.hi);
        if (window < cfg_.reach) t += " (" + size_text(window) + " each way, a chunk further off exists)";
        const auto side = [&](const char* name, const Side& d) {
            std::string x = num(d.regions) + " regions " + name;
            switch (d.stop) {
                case Side::Edge: x += " to the window's edge"; break;
                case Side::Limit: x += " to the top of the address space"; break;
                case Side::Budget: x += ", stopped by the limit of " + num(d.regions) + " regions at " + hex(d.reached); break;
                case Side::Stuck: x += ", stopped: the system did not move on at " + hex(d.reached); break;
                default: break;
            }
            return x;
        };
        t += "; walked " + side("above", s.up) + " and " + side("below", s.down) + " in " + num((s.us + 500) / 1000) + " ms";
        t += "; free runs seen: " + num(s.up.free_regions + s.down.free_regions);
        if (s.largest == 0) t += ", none inside the window that can hold a block";
        else t += ", the largest usable one " + size_text(s.largest) + " at " + hex(s.largest_at) + " (" + size_text(dist(s.largest_at, target)) + (s.largest_at > target ? " above" : " below") + ")";
        const bool cut = s.up.stop == Side::Budget || s.down.stop == Side::Budget || s.up.stop == Side::Stuck || s.down.stop == Side::Stuck;
        if (cut) t += "; the window was not seen in full, so room may exist beyond what was walked";
        else if (s.largest == 0) t += "; the whole window is reserved or committed";
        else t += "; too small for the " + size_text(s.need) + " this request needs";
        if (s.refused) t += "; the system refused " + num(s.refused) + " reservation(s) in runs that fit";
    }
    if (commit_failed) t += "; an arena had the room but the system refused to commit it";
    if (arenas_.empty()) {
        t += "; no arena was set aside at boot";
    } else {
        const Arena* nearest = &arenas_.front();
        uintptr_t best = ~uintptr_t(0);
        for (const Arena& a : arenas_) {
            const uintptr_t d = std::min(dist(a.base, target), dist(a.base + a.size, target));
            if (d < best) best = d, nearest = &a;
        }
        const uintptr_t far = std::max(dist(nearest->base, target), dist(nearest->base + nearest->size, target));
        t += "; " + num(arenas_.size()) + " arena(s), the nearest at " + hex(nearest->base) + " is " + size_text(best) + (nearest->base > target ? " above" : " below") + " the target: " +
             (far >= window ? "out of reach" : nearest->size - nearest->used < n ? "full" : "in reach");
    }
    return t;
}

}  // namespace kc::nearmem
