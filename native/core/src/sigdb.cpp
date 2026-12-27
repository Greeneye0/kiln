// SPDX-License-Identifier: MIT
// gate: binder translation (sigdb: Kiln's names for this build's addresses; only binders and the raw tier consume them)
#include "sigdb.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <stdexcept>
#include <thread>

#include "config.h"
#include "core_version.h"
#include "image.h"
#include "log.h"
#include "module_place.h"
#include "nlohmann/json.hpp"
#include "pe_text.h"
#include "services/hooks_fingerprint.h"

namespace kiln::sigdb {
namespace {

using json = nlohmann::ordered_json;

struct FindSpec {
    std::string text;
    Pattern pattern;
    int64_t offset = 0;
    std::string scope_symbol;
    size_t scope_size = 0;
    bool release = false;
};

// Displacement encodings may widen between builds. Signed values and code addresses
// have a different meaning to a handler and must retain their kind.
using OperandContract = std::set<std::pair<std::string, Hole::Kind>>;
OperandContract operand_contract(const Pattern& pattern) {
    OperandContract operands;
    for (const auto& h : pattern.holes)
        operands.emplace(h.name, h.kind == Hole::U16 || h.kind == Hole::U32 ? Hole::U8 : h.kind);
    return operands;
}

struct SymbolDef {
    std::string name;
    bool probe = false;  // "@name": only captures, every strategy evaluated
    std::vector<FindSpec> find;
};

// A symbol's `sig` block (kiln.hooks typed links, dev.28): the text as loaded, and after resolve() what the
// function's code said about it.
struct SigDef {
    std::string text;          // the block, as JSON
    hooks::fp::Sig sig;        // parsed at resolve (struct declarations of every file are known then)
    SigStatus status = SigStatus::Unresolved;
    std::string note;          // the comparison in words, or why there is none
    std::string fingerprint;   // the code's fingerprint as JSON ("" = none computed)
};

// A symbol's `site` block (mid-link site contracts, since 0.2.0-dev.32.15): the text as loaded, and after resolve() what
// the code around the site said about it.
struct SiteDef {
    std::string text;           // the block, as JSON
    hooks::fp::Site site;       // parsed and bound at resolve
    SigStatus status = SigStatus::Unresolved;
    std::string note;           // the comparison in words, or why there is none
    std::string fingerprint;    // the code's texts as JSON ("" = none computed)
    uintptr_t address = 0;      // the site (0 = unresolved)
};

struct ConstDef {
    std::optional<int64_t> fixed;
    int min_votes = 1;
};

// One build of a feature's measured-build qualification (sigdb.h qualified): the exe it was measured on and the values
// its constants were measured at there.
struct QualBuild {
    std::string sha256;  // lower-case hex
    int64_t steam_build = 0;
    std::vector<std::pair<std::string, int64_t>> constants;
};

struct FeatureDef {
    std::string name;
    std::vector<std::string> symbols, constants;
    bool has_qualification = false;  // the definition has a "qualification" (a malformed one qualifies no build)
    std::vector<QualBuild> qualification;
};

// A feature's "qualification" (sigdb.h qualified): "builds": [{"exe_sha256", "steam_build", "constants": {name:
// value}}], or one "exe_sha256" (+ "steam_build") without measured values. Never a load error: what is not as written
// qualifies nothing (the safe side), so one bad entry cannot take every other definition down.
std::vector<QualBuild> parse_qualification(const json& q) {
    std::vector<QualBuild> out;
    auto sha_ok = [](const json& v) {
        if (!v.is_string() || v.get_ref<const std::string&>().size() != 64) return false;
        for (char ch : v.get_ref<const std::string&>())
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return false;
        return true;
    };
    auto one = [&](const json& b) -> bool {
        if (!b.is_object() || !b.contains("exe_sha256") || !sha_ok(b["exe_sha256"])) return false;
        QualBuild qb;
        qb.sha256 = b["exe_sha256"].get<std::string>();
        if (b.contains("steam_build") && b["steam_build"].is_number_integer()) qb.steam_build = b["steam_build"].get<int64_t>();
        if (b.contains("constants")) {
            if (!b["constants"].is_object()) return false;
            for (auto& [n, v] : b["constants"].items()) {
                if (!v.is_number_integer()) return false;
                qb.constants.emplace_back(n, v.get<int64_t>());
            }
        }
        out.push_back(std::move(qb));
        return true;
    };
    if (!q.is_object()) return {};
    if (q.contains("builds")) {
        if (!q["builds"].is_array()) return {};
        for (const json& b : q["builds"])
            if (!one(b)) return {};
    } else if (!one(q)) {
        return {};
    }
    return out;
}

struct Resolved {
    bool ok = false;
    int64_t value = 0;  // address (symbols, absolute) or constant
    std::string source;
    std::string error;
    // Symbols, disk view only: the first live byte that differs from the file's in the bytes this symbol was matched
    // on or in the first 5 bytes at its address (0 = none), and what the live code jumps to there.
    uintptr_t live_diff = 0;
    std::string live_by;
    // kiln.hooks v2 (hooks map): where the attribution started and the 16 live bytes found there at resolve time,
    // before any Kiln hook could change them. live_at is 0 when the bytes could not be read.
    uintptr_t live_at = 0;
    uint8_t live_bytes[16] = {};
};

struct Vote {
    int64_t value;
    std::string source;
};

std::string hex(int64_t v) {
    char b[32];
    std::snprintf(b, sizeof b, "0x%llx", static_cast<unsigned long long>(v));
    return b;
}

// ---- the code sigdb scans ----
// The exe file's .text (image().file, relocated like the live image) when it is the loaded code, else the live .text.
struct Code {
    pe::CodeView view;
    // The exe file's .text (relocated like the live image), retained on both scan paths so a rel32 capture can be
    // checked against the file even when the live code is scanned. Null when no trustworthy file view exists.
    const uint8_t* file_text = nullptr;
    size_t file_size = 0;
    std::string note;             // why this view (kiln.log, report)
    size_t fixups = 0;            // base relocations applied to the file's copy
    size_t live_diff_bytes = 0;   // live .text bytes that differ from the file's, at the time of the check
    std::vector<pe::DiffRun> runs;
    pe::OtherDiffs in_place;      // those of them that are no hook: another mod's in-place patches (offsets in .text)
    uint32_t text_rva = 0;
    std::vector<uint8_t> private_text;  // relocation/zero-fill buffer; the hashed file view stays pristine
    double ms = 0;
};
Code g_code;
std::once_flag g_code_once;

bool readable(uintptr_t a, size_t n) {
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(reinterpret_cast<const void*>(a), &mbi, sizeof mbi) || mbi.State != MEM_COMMIT) return false;
    if (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) return false;
    const uintptr_t base = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
    return a >= base && a - base <= mbi.RegionSize && n <= mbi.RegionSize - (a - base);
}

std::string module_at(uintptr_t a) {
    HMODULE mod = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(a), &mod) ||
        !mod)
        return "";
    wchar_t path[MAX_PATH];
    const DWORD n = GetModuleFileNameW(mod, path, MAX_PATH);
    if (!n) return "";
    std::filesystem::path pth(std::wstring(path, n));
    char off[32];
    std::snprintf(off, sizeof off, "+0x%llx", static_cast<unsigned long long>(a - reinterpret_cast<uintptr_t>(mod)));
    return to_utf8(pth.filename().wstring()) + off + module_place_suffix(module_path_text(to_utf8(pth.wstring()), u8(paths().game)));
}

// The target of a jmp or call at `a` (E9/E8 rel32, EB rel8, FF 25/FF 15 [rip+disp32], mov rax,imm64 + jmp rax),
// or 0.
template<class ReadSlot>
uintptr_t jump_target_from(uintptr_t a, const uint8_t* p, size_t size, ReadSlot read_slot) {
    int32_t d = 0;
    if (size >= 5 && (p[0] == 0xE9 || p[0] == 0xE8)) return std::memcpy(&d, p + 1, 4), a + 5 + d;
    if (size >= 2 && p[0] == 0xEB) return a + 2 + static_cast<int8_t>(p[1]);
    if (size >= 6 && p[0] == 0xFF && (p[1] == 0x25 || p[1] == 0x15)) {
        std::memcpy(&d, p + 2, 4);
        return read_slot(a + 6 + d);
    }
    if (size >= 12 && p[0] == 0x48 && p[1] == 0xB8 && p[10] == 0xFF && p[11] == 0xE0) {
        uint64_t t = 0;
        std::memcpy(&t, p + 2, 8);
        return static_cast<uintptr_t>(t);
    }
    return 0;
}

uintptr_t jump_target(uintptr_t a) {
    if (!readable(a, 14)) return 0;
    return jump_target_from(a, reinterpret_cast<const uint8_t*>(a), 14, [](uintptr_t slot) -> uintptr_t {
        uintptr_t target = 0;
        if (readable(slot, sizeof target)) std::memcpy(&target, reinterpret_cast<const void*>(slot), sizeof target);
        return target;
    });
}

// Destination attribution, not proof of who wrote the code: follows relays to the first module outside the exe.
std::string patch_destination(uintptr_t t) {
    if (!t) return "bytes changed in place";
    const uintptr_t exe_lo = image().base, exe_hi = image().base + image().size;
    for (int hop = 0; hop < 4; ++hop) {
        if (t < exe_lo || t >= exe_hi) {
            const std::string mod = module_at(t);
            if (!mod.empty()) return "jmp to " + mod;
        }
        const uintptr_t next = jump_target(t);
        if (!next) break;
        t = next;
    }
    // A relay stub (saves registers, then calls the hook): name the first module an absolute address in its first
    // 64 bytes (mov r64, imm64) points into.
    if ((t < exe_lo || t >= exe_hi) && readable(t, 64)) {
        const auto* p = reinterpret_cast<const uint8_t*>(t);
        for (size_t i = 0; i + 10 <= 64; ++i) {
            if ((p[i] & 0xF0) != 0x40 || p[i + 1] < 0xB8 || p[i + 1] > 0xBF) continue;
            uint64_t imm = 0;
            std::memcpy(&imm, p + i + 2, 8);
            const std::string mod = module_at(static_cast<uintptr_t>(imm));
            if (!mod.empty()) {
                char b[48];
                std::snprintf(b, sizeof b, "jmp to a relay at 0x%llx for ", static_cast<unsigned long long>(t));
                return b + mod;
            }
        }
    }
    char b[48];
    std::snprintf(b, sizeof b, "jmp to 0x%llx", static_cast<unsigned long long>(t));
    return b;
}

std::string patched_by(uintptr_t a) { return patch_destination(jump_target(a)); }

// Where a redirected call may go (pe::redirected_call_at): into a loaded module, or to a relay as hookers write
// them. Relays take more than one layout — an indirect jump through a pointer slot at any displacement (greeneye's
// sits 10 bytes past the instruction, XHL's is a per-page pointer table), a trampoline, a generated stub — so follow
// the target's jumps to the landing module instead of matching one byte shape. The shape check stays as a fallback,
// so no previously accepted form is lost. The pristine-build checks around this (file identity, the 1% budget, the
// conservative live fallback) are untouched: a changed exe still fails them, because its differences are not jumps
// into loaded modules.
bool call_lands(uintptr_t to) {
    if (!readable(to, 14)) return false;
    if (!module_at(to).empty()) return true;
    uintptr_t t = jump_target(to);
    for (int hop = 0; hop < 4 && t; ++hop) {
        if (!module_at(t).empty()) return true;
        const uintptr_t next = jump_target(t);
        if (!next) break;
        t = next;
    }
    return pe::relay_shape(reinterpret_cast<const uint8_t*>(to));
}

// One line naming the first difference the hook check rejected: RVA, file/live bytes, and who patched it. Without
// this the fallback clears the diff runs and the log can only say the check failed, never which patch tripped it.
std::string first_difference_note(const uint8_t* file, const uint8_t* live, size_t size, uintptr_t live_text,
                                  uintptr_t image_base, size_t image_size, uint32_t text_rva, size_t off,
                                  uintptr_t code_text, size_t code_size, bool captured = false) {
    if (off >= size) return "";
    const size_t n = std::min<size_t>(8, size - off);
    std::string fb, lb;
    for (size_t i = 0; i < n; ++i) {
        char h[4];
        std::snprintf(h, sizeof h, "%02x ", file[off + i]);
        fb += h;
        std::snprintf(h, sizeof h, "%02x ", live[off + i]);
        lb += h;
    }
    // Attribute from the patch site. A redirected call's first differing byte is in the operand, so the bytes there
    // decode as nothing: back up to the E8 and attribute from the call. The shape check runs without call_lands —
    // the call was rejected, so the landing test is what failed; the targets are what identify it.
    // For the already-checked sample, don't re-read the instruction while naming its destination. An indirect
    // pointer not captured in the sample isn't evidence; the text must not attribute it to a later patch.
    const auto by_at = [&](size_t pos) {
        if (!captured) return patched_by(live_text + pos);
        return patch_destination(jump_target_from(live_text + pos, live + pos, size - pos,
            [&](uintptr_t slot) -> uintptr_t {
                uintptr_t target = 0;
                if (slot >= live_text && slot - live_text < size && size - (slot - live_text) >= sizeof target)
                    std::memcpy(&target, live + (slot - live_text), sizeof target);
                return target;
            }));
    };
    std::string by = by_at(off);
    if (captured || by == "bytes changed in place") {
        for (uintptr_t back = 1; back <= 4 && off >= back; ++back) {
            const size_t start = off - back;
            if (!pe::redirected_call_in_span(file, live, size, start, live_text, code_text, code_size,
                                             image_base, image_size)) continue;
            const std::string call_by = by_at(start);
            if (call_by.rfind("jmp to ", 0) == 0) by = "call redirected to " + call_by.substr(7);
            break;
        }
    }
    char b[320];
    std::snprintf(b, sizeof b, " (first unrecognised difference at RVA 0x%x: file [%s] live [%s], %s)",
                  text_rva + static_cast<uint32_t>(off), fb.c_str(), lb.c_str(), by.c_str());
    return b;
}

// Applies the file's fixups to its mapped copy; false if the view can't be written (no C++ objects here: SEH).
bool relocate_guarded(uint8_t* text, size_t size, const pe::FileText* ft, uint64_t base, size_t* fixups) {
    __try {
        *fixups = pe::relocate_text(text, size, *ft, base);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void init_code() {
    const double t0 = now_ms();
    const ImageInfo& img = image();
    const uintptr_t live = reinterpret_cast<uintptr_t>(img.text);
    g_code.view = {img.text, img.text_size, live, false};
    auto fallback = [&](const std::string& why) {
        g_code.note = "live code (" + why + ")";
        g_code.ms = now_ms() - t0;
    };
    if (!img.file) return fallback("the exe file could not be mapped");
    pe::FileText ft;
    std::string err;
    if (!pe::parse_file_text(img.file, img.file_size, ft, err)) return fallback("exe file: " + err);
    if (ft.timestamp != img.timestamp || ft.size_of_image != img.size ||
        ft.text_rva != live - img.base || ft.text_vsize != img.text_size)
        return fallback("the file's .text is not the loaded one");
    uint8_t* text = img.file + ft.text_raw;
    const size_t size = ft.text_vsize;
    if (ft.file_bytes() < size || !ft.relocs64.empty() || !ft.relocs32.empty()) {
        // call_once retries if any later allocation/logging throws. Mutating the file view here would apply
        // the relocation delta twice on retry. Always start fixups from pristine file bytes.
        g_code.private_text.assign(size, 0);
        std::memcpy(g_code.private_text.data(), text, ft.file_bytes());
        text = g_code.private_text.data();
    }
    if (!ft.relocs64.empty() || !ft.relocs32.empty()) {
        // Fixups land in our private buffer; neither the file nor the hashed mapping is modified.
        if (!relocate_guarded(text, size, &ft, img.base, &g_code.fixups))
            return fallback("cannot apply base relocations to the mapped file");
    }
    g_code.file_text = text;
    g_code.file_size = size;
    g_code.runs = pe::diff_runs(text, img.text, size, ft.text_rva, &g_code.live_diff_bytes);
    if (g_code.live_diff_bytes > size / 100) {
        char b[96];
        std::snprintf(b, sizeof b, "%zu of %zu bytes differ from the file's", g_code.live_diff_bytes, size);
        g_code.runs.clear();
        return fallback(b);
    }
    // What differs is what other mods wrote before this check: hooks, and bytes changed in place (a check skipped, a
    // number raised). Up to 0.2.0-dev.27 one in-place patch sent the whole scan to the live code, where the same
    // start's hooks hid functions: a client with The Worst Map Mod (four map marker patches) and other loaders' hooks
    // lost 20 symbols and 22 features, items.move and items.transaction among them, so two Kiln mods loaded and did
    // nothing (a player's report of 14 Nov 2026).
    // Whose bytes an in-place difference shows is decided by the file's hash. image().sha256 is taken over this very
    // mapping; when it is a verified build record, the file is the game as shipped, the header matched above and at
    // most 1% of the code differs, so the patch is in the live code and the file is what to read. Without a record
    // the file itself may carry the patch (an exe changed on disk after the game started), and a capture read from
    // it could name a place the loaded code does not use: the live scan, as before.
    // The in-place patches are counted and named in kiln.log; a symbol whose own bytes are patched is named by
    // check_live as before.
    g_code.in_place = pe::other_differences(text, img.text, size, live, img.base, img.size, call_lands);
    g_code.text_rva = ft.text_rva;
    if (g_code.in_place.sites && !build_verified(img.side, img.sha256, nullptr)) {
        // Name the first in-place difference (RVA, file/live bytes, who patched it) before the evidence is cleared,
        // so a report says which patch tripped the check.
        const std::string first = first_difference_note(text, img.text, size, live, img.base, img.size, ft.text_rva,
                                                        g_code.in_place.first.front(), live, size);
        g_code.runs.clear();
        g_code.in_place = {};
        return fallback("file/live differences are not recognised inline hooks and the exe file is no verified "
                        "build; the exe may have changed on disk" + first);
    }
    g_code.view = {text, size, live, true};
    g_code.note = "the exe file's code";
    g_code.ms = now_ms() - t0;
}

const pe::CodeView& code() {
    std::call_once(g_code_once, [] {
        init_code();
        const Code& c = g_code;
        if (c.view.disk) {
            KLOG_I("sigdb: scanning %s (.text 0x%zx bytes, %zu base relocations applied); live code differs in %zu "
                   "bytes, %zu runs (hooks or patches made before this check) (%.1f ms)",
                   c.note.c_str(), c.view.size, c.fixups, c.live_diff_bytes, c.runs.size(), c.ms);
            if (c.in_place.sites) {
                std::string at;
                for (uint32_t off : c.in_place.first) at += (at.empty() ? "" : ", ") + hex(int64_t{c.text_rva} + off);
                KLOG_I("sigdb: %zu places (%zu bytes) of the live code are patched in place by another mod, not hooked: "
                       "rva %s%s. The scan reads the file's code, so they hide nothing from Kiln",
                       c.in_place.sites, c.in_place.bytes, at.c_str(),
                       c.in_place.sites > c.in_place.first.size() ? ", ..." : "");
            }
        } else {
            KLOG_W("sigdb: scanning the %s; another engine's hooks can hide functions from Kiln", c.note.c_str());
        }
    });
    return g_code.view;
}

// Scans many patterns over the same bytes on worker threads (each pattern is an independent scan of .text).
// results[i] = scan(*patterns[i], begin, end, limit) where done[i] (a scan that threw is left to the caller).
void scan_many(const std::vector<const Pattern*>& patterns, const uint8_t* begin, const uint8_t* end, size_t limit,
               std::vector<std::vector<const uint8_t*>>& results, std::vector<uint8_t>& done) {
    results.assign(patterns.size(), {});
    done.assign(patterns.size(), 0);
    const unsigned hw = std::max(1u, std::thread::hardware_concurrency());
    const size_t workers = patterns.size() < 32 ? 1 : std::min<size_t>({hw, 8, patterns.size()});
    std::atomic<size_t> next{0};
    auto work = [&] {
        for (size_t i; (i = next.fetch_add(1)) < patterns.size();) {
            try {
                results[i] = scan(*patterns[i], begin, end, limit);
                done[i] = 1;
            } catch (...) {
                results[i].clear();  // not done: try_resolve scans it itself
            }
        }
    };
    std::vector<std::thread> pool;
    for (size_t w = 1; w < workers; ++w) {
        try {
            pool.emplace_back(work);
        } catch (...) {
            break;  // fewer threads; the caller's thread still drains the queue
        }
    }
    work();
    for (auto& t : pool) t.join();
}

// ---- ABI fingerprints (kiln.hooks typed links) ----
// The function's code comes from the exe file's copy only (never the live bytes, which may carry a hook): on the live
// fallback there is no fingerprint. Function bounds come from the image's exception table (read-only data).
size_t fp_bytes(void*, uint64_t addr, uint8_t* out, size_t n) {
    const pe::CodeView& cv = code();
    if (!cv.disk) return 0;
    const uint8_t* f = cv.to_scan(static_cast<uintptr_t>(addr));
    if (!f) return 0;
    n = std::min(n, static_cast<size_t>(cv.end() - f));
    std::memcpy(out, f, n);
    return n;
}
const hooks::fp::Pdata* fp_pdata() {
    static hooks::fp::Pdata p;
    static std::once_flag once;
    std::call_once(once, [] {
        const ImageInfo& img = image();
        if (img.base && img.size) hooks::fp::pdata_init(&p, reinterpret_cast<const uint8_t*>(img.base), img.size);
    });
    return p.table ? &p : nullptr;
}
bool fp_function(void*, uint64_t addr, uint64_t* primary, uint64_t* next) {
    const hooks::fp::Pdata* p = fp_pdata();
    const uint64_t base = image().base;
    if (!p || addr < base) {
        *next = UINT64_MAX;
        return false;
    }
    const bool in = hooks::fp::pdata_lookup(*p, addr - base, primary, next);
    if (in) *primary += base;
    if (*next != UINT64_MAX) *next += base;
    return in;
}
hooks::fp::Fingerprint fingerprint_of(uintptr_t live_addr) {
    hooks::fp::Reader r;
    r.bytes = &fp_bytes;
    r.function = fp_pdata() ? &fp_function : nullptr;
    return hooks::fp::compute(r, live_addr);
}

// The site pass (mid-link site contracts) reads the scanned code: the exe file's (relocated) when it is in use, else the
// live code (the fallback when the file could not be used; another module's patch near a site then fails its contract,
// the safe side).
size_t site_bytes(void*, uint64_t addr, uint8_t* out, size_t n) {
    const pe::CodeView& cv = code();
    const uint8_t* f = cv.to_scan(static_cast<uintptr_t>(addr));
    if (!f) return 0;
    n = std::min(n, static_cast<size_t>(cv.end() - f));
    std::memcpy(out, f, n);
    return n;
}
bool site_part(void* ctx, uint64_t addr, uint64_t* begin, uint64_t* end) {
    const auto& p = *static_cast<const hooks::fp::Pdata*>(ctx);
    const uint64_t base = image().base;
    *begin = 0;
    *end = UINT64_MAX;
    if (addr < base) return false;
    const bool in = hooks::fp::pdata_part(p, addr - base, begin, end);
    if (in || *begin) *begin += base;
    if (*end != UINT64_MAX) *end += base;
    return in;
}
bool site_function(void* ctx, uint64_t addr, uint64_t* primary, uint64_t* next) {
    const auto& p = *static_cast<const hooks::fp::Pdata*>(ctx);
    const uint64_t base = image().base;
    *next = UINT64_MAX;
    if (addr < base) return false;
    const bool in = hooks::fp::pdata_lookup(p, addr - base, primary, next);
    if (in) *primary += base;
    if (*next != UINT64_MAX) *next += base;
    return in;
}
hooks::fp::SiteFingerprint site_fingerprint_of(uintptr_t live_addr, const hooks::fp::Site& site) {
    // the image's exception table, read for this check (cheap: the directory entry; nothing is copied)
    const ImageInfo& img = image();
    hooks::fp::Pdata p;
    const bool table = img.base && img.size && hooks::fp::pdata_init(&p, reinterpret_cast<const uint8_t*>(img.base), img.size);
    hooks::fp::Reader r;
    r.ctx = &p;
    r.bytes = &site_bytes;
    r.part = table ? &site_part : nullptr;
    r.function = table ? &site_function : nullptr;
    return hooks::fp::compute_site(r, live_addr, site);
}

// same_function (sigdb.h) against a given exception table (the host tests give their own).
bool same_function_in(const hooks::fp::Pdata* p, uintptr_t a, uintptr_t b) {
    const uintptr_t base = image().base;
    if (!p || a < base || b < base) return false;
    uint64_t in_a = 0, in_b = 0, next = 0;
    return hooks::fp::pdata_lookup(*p, a - base, &in_a, &next) && hooks::fp::pdata_lookup(*p, b - base, &in_b, &next) &&
           in_a == in_b;
}

// function_start (sigdb.h) against a given exception table and code view (the host tests give their own).
bool function_start_in(const hooks::fp::Pdata* p, const pe::CodeView& cv, uintptr_t a, std::string* why) {
    const ImageInfo& img = image();
    auto no = [&](std::string text) {
        if (why) *why = std::move(text);
        return false;
    };
    const std::string at = a >= img.base && a - img.base < img.size ? "rva " + hex(static_cast<int64_t>(a - img.base))
                                                                     : "address " + hex(static_cast<int64_t>(a));
    const auto text = reinterpret_cast<uintptr_t>(img.text);
    if (!img.text || a < text || a - text >= img.text_size) return no(at + " is not in the exe's code (.text)");
    const std::string no_table = "the exe has no exception table (.pdata), so Kiln cannot tell where its functions start";
    if (!p) return no(no_table);
    int before = -1;
    if (a > text) {
        // the file's byte when its code is in use: another engine may have written the live one
        // kiln-game-value: not a game value: the byte right before the address (the padding a function starts behind)
        const uintptr_t prev = a - 1;
        const uint8_t* b = cv.to_scan(prev);
        before = b ? *b : *reinterpret_cast<const uint8_t*>(prev);
    }
    const uint64_t rva = a - img.base;
    uint64_t fn = 0;
    switch (hooks::fp::entry_of(*p, rva, before, &fn)) {
        case hooks::fp::Entry::Start:
        case hooks::fp::Entry::Leaf: return true;
        case hooks::fp::Entry::Inside:
            return no(at + " is " + hex(static_cast<int64_t>(rva - fn)) + " bytes into the function at rva " +
                      hex(static_cast<int64_t>(fn)) + ", not where a function starts (the exe's exception table)");
        case hooks::fp::Entry::Part:
            return no(at + " begins a later part of the function at rva " + hex(static_cast<int64_t>(fn)) +
                      ", not where a function starts (the exe's exception table)");
        case hooks::fp::Entry::Between:
            return no(at + " is in no function of the exe's exception table and not where a function without one starts "
                           "(on a 16-byte boundary behind int3 or ret padding)");
        case hooks::fp::Entry::NoTable: break;
    }
    return no(no_table);
}

const char* sig_status_name(SigStatus s) {
    switch (s) {
        case SigStatus::Match: return "match";
        case SigStatus::Mismatch: return "mismatch";
        case SigStatus::Unknown: return "unknown";
        case SigStatus::Unresolved: return "unresolved";
        case SigStatus::Bad: return "bad";
    }
    return "?";
}

// One self-contained set of definitions resolved against the running image. The core is one Resolver; each mod
// fragment is another, with the core as its parent so a fragment strategy can be scoped to a core symbol.
class Resolver {
public:
    explicit Resolver(const Resolver* parent = nullptr) : parent_(parent) {}

    std::string load_error;  // set by load(); non-empty = the file is unusable as a whole

    // Reads one definitions file into this resolver. require_prefix (a fragment's "<id>/") rejects any name that is
    // not in that namespace. Appends, so the core can merge server.json + server.d/*.json.
    bool load(const std::filesystem::path& file, const std::string& require_prefix) {
        json doc;
        if (!read_doc(file, &doc)) return false;
        return load_doc(doc, require_prefix, false);
    }

    // A build pack's definitions overlay (docs/kiln/build-packs.md, since 0.2.0-dev.32.15), after every file loaded:
    // {"format": 1, "overlay": 1, ...} whose symbols, constants, features, sigs, sites and structs replace the loaded entries of
    // the same name (a symbol entry with its own descriptor or without one), add new names, and whose "remove":
    // {section: [names]} drops names. The same rules as load() for each entry; one bad entry refuses the whole overlay,
    // and it is checked on a copy first, so a refused overlay leaves the loaded definitions as they were.
    // The values a loaded definition measured on the running exe (its qualification's entry for image().sha256) stay as
    // they are: an overlay that changes or drops one (or removes the feature) is refused, so a pack's record can never
    // stand in for a measurement (pr-q6: a record never overrides a value the definition measured on the same exe). A
    // key given twice anywhere in the overlay, or a feature whose qualification lists an exe twice, refuses it too.
    bool load_overlay(const std::filesystem::path& file, std::string* why) {
        load_error.clear();
        json doc;
        if (read_doc(file, &doc, true) && !(doc.contains("overlay") && doc["overlay"].is_number_integer() && doc["overlay"] == 1))
            load_error = "not a definitions overlay (\"overlay\": 1)";
        if (!load_error.empty()) {
            if (why) *why = load_error;
            return false;
        }
        Resolver trial(*this);
        bool loaded = false;
        try {
            loaded = trial.load_doc(doc, "", true);
        } catch (const std::exception& e) {
            trial.load_error = std::string("unreadable entry: ") + e.what();
        }
        if (!loaded) {
            load_error = trial.load_error;
            if (why) *why = load_error;
            return false;
        }
        const auto remove = doc.find("remove");
        if (remove != doc.end() && !remove->is_object()) {
            if (why) *why = "\"remove\" is not {section: [names]}";
            return false;
        }
        if (remove != doc.end())
            for (const auto& [section, names] : remove->items()) {
                if (!names.is_array() || !std::all_of(names.begin(), names.end(), [](const json& n) { return n.is_string(); })) {
                    if (why) *why = "remove." + section + " is not a list of names";
                    return false;
                }
                for (const json& n : names) {
                    const std::string name = n.get<std::string>();
                    if (section == "symbols") {
                        trial.defs_.erase(name);
                        if (trial.inline_sigs_.erase(name)) trial.sigs_.erase(name);
                        if (trial.inline_sites_.erase(name)) trial.sites_.erase(name);
                    } else if (section == "constants") {
                        trial.const_defs_.erase(name);
                    } else if (section == "features") {
                        std::erase_if(trial.features_, [&](const FeatureDef& f) { return f.name == name; });
                    } else if (section == "sigs") {
                        trial.sigs_.erase(name);
                    } else if (section == "sites") {
                        trial.sites_.erase(name), trial.inline_sites_.erase(name);
                    } else if (section == "structs") {
                        trial.structs_.erase(name);
                    } else {
                        if (why) *why = "remove." + section + " is no section of definitions";
                        return false;
                    }
                }
            }
        std::set<std::string> touched;
        if (doc.contains("features") && doc["features"].is_object())
            for (const auto& [name, f] : doc["features"].items()) touched.insert(name);
        if (remove != doc.end() && remove->contains("features"))
            for (const json& n : (*remove)["features"]) touched.insert(n.get<std::string>());
        for (const std::string& name : touched) {
            const QualBuild* before = measured_on(features_, name, image().sha256);
            if (!before) continue;
            const QualBuild* after = measured_on(trial.features_, name, image().sha256);
            auto sorted = [](std::vector<std::pair<std::string, int64_t>> v) { return std::sort(v.begin(), v.end()), v; };
            if (!after || sorted(after->constants) != sorted(before->constants)) {
                if (why) *why = "feature " + name + ": the overlay changes or drops the values its definition measured on this game build";
                return false;
            }
        }
        *this = std::move(trial);
        return true;
    }

    // The qualification entry for exe of the last definition named `name` (the one resolve() and qualified() judge by).
    static const QualBuild* measured_on(const std::vector<FeatureDef>& features, const std::string& name, const std::string& exe) {
        const FeatureDef* def = nullptr;
        for (const FeatureDef& f : features)
            if (f.name == name) def = &f;
        if (!def || !def->has_qualification || exe.empty()) return nullptr;
        const QualBuild* listed = nullptr;
        for (const QualBuild& q : def->qualification)
            if (q.sha256 == exe) listed = &q;
        return listed;
    }

    // unique_keys (an overlay): a key given twice in one object refuses the file (JSON keeps the last; a pack never
    // relies on which)
    bool read_doc(const std::filesystem::path& file, json* doc, bool unique_keys = false) {
        std::ifstream in(file);
        if (!in) {
            load_error = "cannot open " + to_utf8(file.wstring());
            return false;
        }
        std::vector<std::set<std::string>> keys;
        std::string twice;
        const json::parser_callback_t unique = [&](int, json::parse_event_t event, json& parsed) {
            if (event == json::parse_event_t::object_start) keys.emplace_back();
            else if (event == json::parse_event_t::object_end && !keys.empty()) keys.pop_back();
            else if (event == json::parse_event_t::key && !keys.empty() && parsed.is_string() &&
                     !keys.back().insert(parsed.get<std::string>()).second && twice.empty())
                twice = parsed.get<std::string>();
            return true;
        };
        try {
            *doc = unique_keys ? json::parse(in, unique, true, true) : json::parse(in, nullptr, true, true);
        } catch (const std::exception& e) {
            load_error = std::string("parse error: ") + e.what();
            return false;
        }
        if (!twice.empty()) {
            load_error = "the key \"" + twice + "\" is given twice in one object";
            return false;
        }
        if (!doc->is_object() || !doc->contains("format") || !(*doc)["format"].is_number_integer() || (*doc)["format"] != 1) {
            load_error = "unsupported format";
            return false;
        }
        return true;
    }

    // One definitions document. replace (an overlay): an entry replaces a loaded one of the same name instead of
    // being an error.
    bool load_doc(const json& doc, const std::string& require_prefix, bool replace) {
        auto check_prefix = [&](const std::string& name) -> bool {
            if (require_prefix.empty()) return true;
            const std::string bare = (!name.empty() && name[0] == '@') ? name.substr(1) : name;
            if (bare.rfind(require_prefix, 0) == 0) return true;
            load_error = "name '" + name + "' must start with '" + require_prefix + "'";
            return false;
        };
        const json no_entries = json::object();
        const json& symbols = doc.contains("symbols") ? doc["symbols"] : no_entries;
        if (!symbols.is_object()) {
            load_error = "\"symbols\" is not an object";
            return false;
        }
        for (auto& [name, sym] : symbols.items()) {
            if (!check_prefix(name)) return false;
            if (!sym.is_object()) {
                load_error = "symbol " + name + " is not an object";
                return false;
            }
            SymbolDef def;
            def.name = name;
            def.probe = !name.empty() && name[0] == '@';
            if (replace) {  // the overlay's entry replaces the loaded one whole: its descriptor and site contract too
                defs_.erase(name);
                if (inline_sigs_.erase(name)) sigs_.erase(name);
                if (inline_sites_.erase(name)) sites_.erase(name);
            }
            if (sym.contains("sig")) {
                if (replace) sigs_.erase(name);
                if (!add_sig(name, sym["sig"])) return false;
                inline_sigs_.insert(name);
            }
            if (sym.contains("site")) {
                if (replace) sites_.erase(name);
                if (!add_site(name, sym["site"])) return false;
                inline_sites_.insert(name);
            }
            // A name that only other patterns capture has no strategies of its own: its entry then holds just the
            // descriptor (or the site contract).
            if (!sym.contains("find") && (sym.contains("sig") || sym.contains("site"))) continue;
            if (!sym.contains("find") || !sym["find"].is_array()) {
                load_error = name + ": no \"find\" list";
                return false;
            }
            for (auto& f : sym["find"]) {
                if (!f.is_object()) {
                    load_error = name + ": a strategy is not an object";
                    return false;
                }
                FindSpec spec;
                spec.text = f.value("pattern", "");
                spec.offset = f.value("offset", 0);
                if (f.contains("scope")) {
                    spec.scope_symbol = f["scope"].value("symbol", "");
                    spec.scope_size = f["scope"].value("size", 0);
                }
                std::string perr;
                if (!parse_pattern(spec.text, spec.pattern, perr)) {
                    load_error = name + ": " + perr;
                    return false;
                }
                def.find.push_back(std::move(spec));
            }
            if (!defs_.emplace(name, std::move(def)).second) {
                load_error = "symbol " + name + " is defined twice";
                return false;
            }
        }
        if (doc.contains("constants")) {
            for (auto& [name, c] : doc["constants"].items()) {
                if (!check_prefix(name)) return false;
                ConstDef def;
                if (!c.is_object() || (c.contains("value") && !c["value"].is_number_integer())) {
                    load_error = "constant " + name + " is not an object with a whole-number value";
                    return false;
                }
                if (c.contains("value")) def.fixed = c["value"].get<int64_t>();
                def.min_votes = c.value("min_votes", 1);
                if (replace) const_defs_.erase(name);
                if (!const_defs_.emplace(name, def).second) {
                    load_error = "constant " + name + " is defined twice";
                    return false;
                }
            }
        }
        // Descriptors of typed links (kiln.hooks, dev.28): "structs" declares the structs they name; "sigs" gives a
        // symbol a descriptor outside its own entry (a symbol another file defines, or one only captures name).
        if (doc.contains("structs")) {
            std::string err;
            hooks::fp::Structs parsed;
            if (!hooks::fp::parse_structs(doc["structs"].dump(), replace ? &parsed : &structs_, &err)) {
                load_error = err;
                return false;
            }
            for (auto& [n, d] : parsed) structs_.insert_or_assign(n, std::move(d));
        }
        if (doc.contains("sigs")) {
            for (auto& [name, sig] : doc["sigs"].items()) {
                if (!check_prefix(name)) return false;
                if (replace) sigs_.erase(name), inline_sigs_.erase(name);
                if (!add_sig(name, sig)) return false;
            }
        }
        // Mid-link site contracts (since 0.2.0-dev.32.15): "sites" gives a symbol its contract outside its own entry (a
        // symbol another file defines).
        if (doc.contains("sites")) {
            for (auto& [name, site] : doc["sites"].items()) {
                if (!check_prefix(name)) return false;
                if (replace) sites_.erase(name), inline_sites_.erase(name);
                if (!add_site(name, site)) return false;
            }
        }
        if (doc.contains("features")) {
            for (auto& [name, f] : doc["features"].items()) {
                if (!check_prefix(name)) return false;
                FeatureDef def;
                def.name = name;
                const auto names_ok = [&](const char* key) {
                    return !f.contains(key) || (f[key].is_array() && std::all_of(f[key].begin(), f[key].end(),
                                                                                [](const json& n) { return n.is_string(); }));
                };
                if (!f.is_object() || !names_ok("symbols") || !names_ok("constants")) {
                    load_error = "feature " + name + ": symbols and constants are not lists of names";
                    return false;
                }
                if (f.contains("symbols")) def.symbols = f["symbols"].get<std::vector<std::string>>();
                if (f.contains("constants")) def.constants = f["constants"].get<std::vector<std::string>>();
                if (f.contains("qualification")) {
                    def.has_qualification = true;
                    def.qualification = parse_qualification(f["qualification"]);
                    std::set<std::string> exes;
                    for (const QualBuild& q : def.qualification)
                        if (replace && !exes.insert(q.sha256).second) {
                            load_error = "feature " + name + ": its qualification lists game build " + q.sha256.substr(0, 8) + " twice";
                            return false;
                        }
                    if (replace && def.qualification.empty()) {
                        load_error = "feature " + name + ": its qualification is not a list of measured builds";
                        return false;
                    }
                }
                // an overlay's entry replaces every loaded definition of the name (the last one is the one judged)
                if (replace) std::erase_if(features_, [&](const FeatureDef& o) { return o.name == name; });
                features_.push_back(std::move(def));
            }
        }
        return true;
    }

    // The first name of `doc` that is defined already ("symbol <name>", "constant <name>", "struct <name>", "sig <name>",
    // "site <name>", "feature <name>"); empty when none. load_definitions leaves such a .d file out whole: load_doc
    // would refuse the names from there on (half a file), and a feature given twice would be judged by the later
    // definition alone (an older install's feature list over this release's). load_doc itself takes a feature twice.
    std::string taken(const json& doc) const {
        for (const std::string& n : definition_names(doc)) {
            const size_t sp = n.find(' ');
            const std::string kind = n.substr(0, sp), name = n.substr(sp + 1);
            if ((kind == "symbol" && defs_.count(name)) || (kind == "constant" && const_defs_.count(name)) ||
                (kind == "struct" && structs_.count(name)) || (kind == "sig" && sigs_.count(name)) ||
                (kind == "site" && sites_.count(name)) ||
                (kind == "feature" && std::any_of(features_.begin(), features_.end(), [&](const FeatureDef& f) { return f.name == name; })))
                return n;
        }
        return {};
    }

    // Every name `doc` defines, as taken() words them (in the document's order). Each may be defined by one file only
    // (tools/sigport/sides.py merged says the same of the repository's files).
    static std::vector<std::string> definition_names(const json& doc) {
        std::vector<std::string> out;
        const auto keys = [&](const char* section, const char* kind) {
            if (doc.contains(section) && doc[section].is_object())
                for (const auto& [name, v] : doc[section].items()) out.push_back(std::string(kind) + " " + name);
        };
        if (doc.contains("symbols") && doc["symbols"].is_object())
            for (const auto& [name, sym] : doc["symbols"].items()) {
                if (!sym.is_object()) continue;
                if (sym.contains("sig")) out.push_back("sig " + name);
                if (sym.contains("site")) out.push_back("site " + name);
                if (sym.contains("find") || (!sym.contains("sig") && !sym.contains("site"))) out.push_back("symbol " + name);
            }
        keys("constants", "constant");
        keys("structs", "struct");
        keys("sigs", "sig");
        keys("sites", "site");
        keys("features", "feature");
        return out;
    }

    // A release can supply strategies only for an existing named symbol. The installed
    // fragment continues to own the namespace, descriptors and constant declarations.
    void add_overrides(const json& mods, std::string_view id) {
        if (!mods.is_object()) return;
        const auto mod = mods.find(std::string(id));
        if (mod == mods.end() || !mod->is_object()) return;
        const std::string prefix = std::string(id) + "/";
        std::set<std::string> addresses, constants;
        for (const auto& [name, sig] : sigs_) addresses.insert(name);
        for (const auto& [name, c] : const_defs_) constants.insert(name);
        for (const auto& [name, def] : defs_) {
            if (!def.probe) addresses.insert(name);
            for (const auto& find : def.find)
                for (const auto& h : find.pattern.holes)
                    (h.kind == Hole::Rel32 ? addresses : constants).insert(h.name);
        }
        for (const auto& [name, rows] : mod->items()) {
            if (!name.starts_with(prefix) || !addresses.contains(name) || !rows.is_array()) continue;
            for (const auto& row : rows) {
                try {
                    FindSpec spec;
                    spec.text = row.at("pattern").get<std::string>();
                    if (auto offset = row.find("offset"); offset != row.end()) {
                        if (!offset->is_number_integer() ||
                            (offset->is_number_unsigned() && offset->get<uint64_t>() > INT64_MAX))
                            throw std::runtime_error("offset must be a signed integer");
                        spec.offset = offset->get<int64_t>();
                    }
                    spec.release = true;
                    std::string why;
                    if (!parse_pattern(spec.text, spec.pattern, why)) throw std::runtime_error(why);
                    if (std::any_of(spec.pattern.holes.begin(), spec.pattern.holes.end(),
                                    [&](const Hole& h) {
                                        const auto& declared = h.kind == Hole::Rel32 ? addresses : constants;
                                        return !h.name.starts_with(prefix) || !declared.contains(h.name);
                                    }))
                        throw std::runtime_error("operand was not declared by this mod");
                    if (row.contains("scope")) throw std::runtime_error("release patterns must scan all of .text");
                    auto installed = defs_.find(name);
                    if (installed != defs_.end()) {
                        const auto replacement = operand_contract(spec.pattern);
                        bool authored = false, compatible = false;
                        for (const auto& f : installed->second.find) {
                            if (f.release) continue;
                            authored = true;
                            const auto required = operand_contract(f.pattern);
                            if (std::includes(replacement.begin(), replacement.end(), required.begin(), required.end()))
                                compatible = true;
                        }
                        if (authored && !compatible) throw std::runtime_error("override omits or changes a shipped operand");
                    }
                    auto& def = defs_[name];  // a rel32 capture can be the only shipped declaration
                    def.name = name;
                    def.find.push_back(std::move(spec));
                    release_names_.insert(name);
                } catch (const std::exception& e) {
                    KLOG_W("sigdb: build override for %s ignored: %s", name.c_str(), e.what());
                }
            }
        }
    }

    void log_fragment_sources() const {
        for (const auto& [name, r] : symbols_)
            if (r.ok && !name.empty() && name[0] != '@')
                KLOG_I("sigdb: mod symbol %s resolved using %s (%s)", name.c_str(),
                       r.source.find("build override: ") != std::string::npos ? "Kiln's build override" : "the mod's shipped fragment",
                       r.source.c_str());
    }

    bool add_sig(const std::string& name, const json& sig) {
        if (!name.empty() && name[0] == '@') {
            load_error = name + ": a probe has no descriptor (describe the symbol it captures)";
            return false;
        }
        SigDef def;
        def.text = sig.dump();
        if (!sigs_.emplace(name, std::move(def)).second) {
            load_error = "symbol " + name + " has two sig blocks";
            return false;
        }
        return true;
    }

    bool add_site(const std::string& name, const json& site) {
        if (!name.empty() && name[0] == '@') {
            load_error = name + ": a probe has no site contract (give it to the symbol a mid link uses)";
            return false;
        }
        SiteDef def;
        def.text = site.dump();
        if (!sites_.emplace(name, std::move(def)).second) {
            load_error = "symbol " + name + " has two site contracts";
            return false;
        }
        return true;
    }

    void resolve() {
        const double t0 = now_ms();
        symbols_.clear();
        constants_.clear();
        feature_ok_.clear();
        captures_.clear();
        matched_.clear();
        state_.clear();
        conflicted_.clear();
        spans_.clear();
        prescan_.clear();

        // Every unscoped strategy scans all of .text: do those scans up front, in parallel. The bytes don't change
        // under us (the file's copy is ours; the live fallback is scanned as before, just sooner).
        const pe::CodeView& cv = code();
        {
            std::vector<const Pattern*> patterns;
            std::vector<std::string> tags;
            for (auto& [name, def] : defs_)
                for (size_t i = 0; i < def.find.size(); ++i)
                    if (!def.find[i].release && def.find[i].scope_symbol.empty()) {
                        patterns.push_back(&def.find[i].pattern);
                        tags.push_back(name + ".find[" + std::to_string(i) + "]");
                    }
            std::vector<std::vector<const uint8_t*>> hits;
            std::vector<uint8_t> done;
            scan_many(patterns, cv.scan, cv.end(), 2, hits, done);
            for (size_t k = 0; k < tags.size(); ++k)
                if (done[k]) prescan_.emplace(std::move(tags[k]), std::move(hits[k]));
        }

        // Fixed point: an unscoped strategy may capture (via a rel32 hole) the very symbol another strategy is
        // scoped to, so we resolve, promote rel32-captured symbols, and repeat until nothing new resolves. This is
        // the "resolve rel32-captured symbols before scoped searches" fix: a scope symbol reached only through a
        // rel32 capture is available by the time a scoped strategy needs it.
        auto resolve_shipped = [&] {
            bool progress = true;
            for (size_t guard = 0; progress && guard <= defs_.size() + 4; ++guard) {
                progress = false;
                for (auto& [name, def] : defs_)
                    if (try_resolve(name, def, false)) progress = true;
                if (promote_symbol_votes()) progress = true;
            }
        };
        resolve_shipped();
        // Try the producers of a shipped scope before falling back for its consumer.
        // A successful port can also unblock a probe which supplies that scope via rel32.
        if (!release_names_.empty()) {
            std::map<std::string, std::set<std::string>> dependencies;
            for (const auto& [name, def] : defs_) {
                for (const auto& f : def.find) {
                    if (!f.scope_symbol.empty()) dependencies[name].insert(f.scope_symbol);
                    for (const auto& h : f.pattern.holes)
                        if (h.kind == Hole::Rel32 && h.name != name) dependencies[h.name].insert(name);
                }
            }
            std::set<std::string> visited;
            std::function<void(const std::string&)> restore = [&](const std::string& name) {
                if (!visited.insert(name).second || symbols_[name].ok) return;
                if (auto deps = dependencies.find(name); deps != dependencies.end())
                    for (const auto& dep : deps->second)
                        if (defs_.contains(dep) || dependencies.contains(dep)) restore(dep);
                if (!release_names_.contains(name) || symbols_[name].ok || conflicted_.contains(name)) return;
                state_.erase(name);
                if (try_resolve(name, defs_.at(name), true)) {
                    promote_symbol_votes();
                    resolve_shipped();
                }
            };
            for (const auto& name : release_names_) restore(name);
        }

        // Final pass: record errors for anything still unresolved, and finalize constants.
        for (auto& [name, def] : defs_) {
            if (state_[name] == 2) continue;
            Resolved& r = symbols_[name];
            if (r.error.empty()) r.error = "unresolved";
        }
        promote_symbol_votes();  // one last promotion in case the loop hit the guard
        check_agreement(cv);
        finalize_constants();

        for (const FeatureDef& f : features_) {
            bool ok = true;
            for (auto& s : f.symbols) ok = ok && symbols_.count(s) && symbols_[s].ok;
            for (auto& c : f.constants) ok = ok && constants_.count(c) && constants_[c].ok;
            feature_ok_[f.name] = ok;
        }
        if (cv.disk) check_live(cv);
        prescan_.clear();
        check_sigs();
        check_sites();
        ms_ = now_ms() - t0;
    }

    // Every described symbol against its function's code (hooks_fingerprint.h). A core descriptor whose function
    // does not fit is off ("sig/<symbol>" is not a feature then); the symbol itself still resolves.
    void check_sigs() {
        namespace fp = hooks::fp;
        fp::Structs structs = structs_;
        if (parent_)
            for (auto& [n, d] : parent_->structs_) structs.emplace(n, d);
        for (auto& [name, def] : sigs_) {
            def.fingerprint.clear();
            std::string err;
            if (!fp::parse_sig(def.text, structs, parent_ != nullptr, &def.sig, &err)) {
                def.status = SigStatus::Bad;
                def.note = err;
                KLOG_E("hooks: %s: the descriptor is malformed: %s", name.c_str(), err.c_str());
                continue;
            }
            int64_t addr = 0;
            auto it = symbols_.find(name);
            if (it == symbols_.end() || !it->second.ok) {
                def.status = SigStatus::Unresolved;
                def.note = it == symbols_.end() ? "not defined" : it->second.error.empty() ? "unresolved" : it->second.error;
                continue;
            }
            addr = it->second.value;
            const fp::Fingerprint f = fingerprint_of(static_cast<uintptr_t>(addr));
            def.fingerprint = fp::to_json(f);
            switch (fp::check_sig(def.sig, f, &def.note)) {
                case fp::Verdict::Match:
                    def.status = SigStatus::Match;
                    KLOG_I("hooks: %s: %s: ok", name.c_str(), def.note.c_str());
                    break;
                case fp::Verdict::Mismatch:
                    def.status = SigStatus::Mismatch;
                    KLOG_W("hooks: %s: refused: %s; typed hooks and calls of it are off, the symbol still resolves",
                           name.c_str(), def.note.c_str());
                    break;
                default:
                    def.status = SigStatus::Unknown;
                    KLOG_W("hooks: %s: refused: %s; typed hooks and calls of it are off, the symbol still resolves",
                           name.c_str(), def.note.c_str());
                    break;
            }
        }
    }

    // Every mid-link site contract against the code around its site (hooks_fingerprint.h compute_site). One that does
    // not hold, or that cannot be decided, keeps its site's mid links out (site_failure) and, once the definitions are
    // in, holds every feature naming a symbol there (load_and_resolve, load_fragment).
    void check_sites() {
        namespace fp = hooks::fp;
        size_t ok = 0;
        for (auto& [name, def] : sites_) {
            def.fingerprint.clear();
            def.address = 0;
            auto it = symbols_.find(name);
            if (it != symbols_.end() && it->second.ok) def.address = static_cast<uintptr_t>(it->second.value);
            std::string err;
            if (!fp::parse_site(def.text, &def.site, &err)) {
                def.status = SigStatus::Bad;  // a resolved site with a contract nobody can read holds its features
                def.note = "the site contract is malformed: " + err;
                KLOG_E("hooks: %s: %s", name.c_str(), def.note.c_str());
                continue;
            }
            if (!def.address) {
                def.status = SigStatus::Unresolved;
                def.note = it == symbols_.end() ? "not defined" : it->second.error.empty() ? "unresolved" : it->second.error;
                continue;
            }
            std::string missing, unchecked;
            auto lookup = [](void* self, const std::string& n, int64_t* v) {
                const Resolver* r = static_cast<const Resolver*>(self);
                return r->constant(n, v) || (r->parent_ && r->parent_->constant(n, v));
            };
            // a slot whose constant did not resolve is left out (fp::drop_unbound): its link needs the constant too
            if (!fp::bind_site(&def.site, lookup, this, &missing)) fp::drop_unbound(&def.site, &unchecked);
            const fp::SiteFingerprint f = site_fingerprint_of(def.address, def.site);
            def.fingerprint = fp::site_json(def.site, f);
            switch (fp::check_site(def.site, f, &def.note)) {
                case fp::Verdict::Match: def.status = SigStatus::Match; break;
                case fp::Verdict::Mismatch: def.status = SigStatus::Mismatch; break;
                default: def.status = SigStatus::Unknown; break;
            }
            if (!unchecked.empty()) def.note += "; not checked: " + unchecked + " (a constant did not resolve)";
            // The live-code fallback (init_code): another module's hook in the code the pass walked changes what it
            // sees, so the reason says so and names the hook the walk met (since 0.2.0-dev.32.15).
            if (def.status != SigStatus::Match && !code().disk) {
                def.note += "; this start reads the game's " + g_code.note;
                if (f.exit)
                    def.note += ", and another module hooked that code at rva " + hex(static_cast<int64_t>(f.exit - image().base)) +
                                " (" + patched_by(static_cast<uintptr_t>(f.exit)) + "): that hook, not the game build, may be what the "
                                "contract sees";
                else
                    def.note += ", so a hook or patch another module made there, not the game build, may be what the contract sees";
            }
            if (def.status == SigStatus::Match) {
                ++ok;
                continue;
            }
            KLOG_W("hooks: %s: the mid-link site contract does not hold on this game build (%s): %s; mid links there "
                   "are refused and the features that need it held",
                   name.c_str(), sig_status_name(def.status), def.note.c_str());
        }
        size_t resolved = 0;
        for (const auto& [n, d] : sites_) resolved += d.address != 0;
        if (!sites_.empty())
            KLOG_I("hooks: %zu/%zu mid-link site contracts hold on this game build (%zu more name a symbol it does not have)",
                   ok, resolved, sites_.size() - resolved);
    }
    // The site contracts of these definitions that resolved and do not hold: (address, why).
    std::vector<std::pair<uintptr_t, std::string>> failed_sites() const {
        std::vector<std::pair<uintptr_t, std::string>> v;
        for (auto& [n, d] : sites_)
            if (d.address && d.status != SigStatus::Match)
                v.emplace_back(d.address, n + ": the mid-link site contract does not hold on this game build: " + d.note);
        return v;
    }
    // Why a mid link at `a` may not go in (a site contract there does not hold); false when none says so.
    bool site_failure(uintptr_t a, std::string* why) const {
        for (auto& [n, d] : sites_)
            if (d.address == a && d.status != SigStatus::Match) {
                if (why) *why = n + ": the mid-link site contract does not hold on this game build: " + d.note;
                return true;
            }
        return false;
    }
    bool site(std::string_view name, SiteInfo* out) const {
        auto it = sites_.find(std::string(name));
        if (it == sites_.end()) return false;
        if (out) {
            out->symbol = it->first;
            out->status = it->second.status;
            out->text = it->second.note;
            out->fingerprint = it->second.fingerprint;
            out->address = it->second.address;
        }
        return true;
    }
    std::vector<std::string> site_names() const {
        std::vector<std::string> v;
        for (auto& [n, d] : sites_) v.push_back(n);
        return v;
    }

    bool sig(std::string_view name, SigInfo* out) const {
        auto it = sigs_.find(name);
        if (it == sigs_.end()) return false;
        if (out) {
            out->descriptor = it->second.sig;
            out->symbol = it->first;
            out->status = it->second.status;
            out->text = it->second.note;
            out->json = it->second.text;
            out->fingerprint = it->second.fingerprint;
            out->address = 0;
            auto s = symbols_.find(it->first);
            if (s != symbols_.end() && s->second.ok) out->address = static_cast<uintptr_t>(s->second.value);
        }
        return true;
    }
    bool sig_status(std::string_view name, uintptr_t* address, SigStatus* status, std::string* text) const {
        auto it = sigs_.find(name);
        if (it == sigs_.end()) return false;
        *status = it->second.status;
        *text = *status == SigStatus::Match ? std::string{} : it->second.note;
        *address = 0;
        auto s = symbols_.find(it->first);
        if (s != symbols_.end() && s->second.ok) *address = static_cast<uintptr_t>(s->second.value);
        return true;
    }
    bool sig_at(uintptr_t a, SigInfo* out) const {
        for (auto& [n, d] : sigs_) {
            auto s = symbols_.find(n);
            if (s != symbols_.end() && s->second.ok && static_cast<uintptr_t>(s->second.value) == a) return sig(n, out);
        }
        return false;
    }
    std::vector<std::string> sig_names() const {
        std::vector<std::string> v;
        for (auto& [n, d] : sigs_) v.push_back(n);
        return v;
    }
    std::string structs_json() const {
        json j = json::object();
        for (auto& [n, d] : structs_) {
            json s;
            s["size"] = d.size;
            s["align"] = d.align;
            json fields = json::array();
            for (auto& f : d.fields) fields.push_back({{"name", f.name}, {"type", f.type}, {"offset", f.offset}});
            s["fields"] = fields;
            j[n] = s;
        }
        return j.dump();
    }

    // Symbols whose live bytes differ from the file's: in the bytes a strategy matched on (that strategy would no
    // longer match the live code) or in the first 5 bytes at the symbol's address (a hook at its entry).
    void check_live(const pe::CodeView& cv) {
        auto first_diff = [&](uintptr_t a, size_t n) -> uintptr_t {
            const uint8_t* f = cv.to_scan(a);
            if (!f) return 0;
            n = std::min<size_t>(n, cv.end() - f);
            const auto* l = reinterpret_cast<const uint8_t*>(a);
            for (size_t i = 0; i < n; ++i)
                if (f[i] != l[i]) return a + i;
            return 0;
        };
        for (auto& [name, r] : symbols_) r.live_diff = 0, r.live_by.clear();
        for (auto& [tag, span] : spans_) {  // tag = "<symbol>.find[i]"
            auto it = symbols_.find(tag.substr(0, tag.rfind(".find[")));
            if (it == symbols_.end() || !it->second.ok || it->second.live_diff) continue;
            it->second.live_diff = first_diff(span.first, span.second);
        }
        for (auto& [name, r] : symbols_) {
            if (!r.ok) continue;
            uintptr_t d = r.live_diff;
            if (!d && name[0] != '@') d = first_diff(static_cast<uintptr_t>(r.value), 5);
            if (!d) continue;
            r.live_diff = d;
            // Attribute from the symbol's entry when it is patched there (the usual hook), else from the first
            // differing byte.
            uintptr_t at = (name[0] != '@' && first_diff(static_cast<uintptr_t>(r.value), 5))
                               ? static_cast<uintptr_t>(r.value)
                               : d;
            r.live_by = patched_by(at);
            // A redirected call (pe::only_hook_differences): the opcode is in place and the first differing byte is
            // in its operand, so the bytes there decode as nothing. Record the call itself and say where it goes.
            // The call is the one the difference check accepted (an E8 among the unchanged operand bytes before `d`
            // is not it: its two targets do not read as a redirected call).
            if (at == d && cv.disk) {
                const auto* live = reinterpret_cast<const uint8_t*>(cv.live);
                for (uintptr_t back = 1; back <= 4 && d - cv.live >= back; ++back) {
                    const size_t start = static_cast<size_t>(d - cv.live - back);
                    if (!pe::redirected_call_at(cv.scan, live, cv.size, start, cv.live, image().base, image().size, call_lands))
                        continue;
                    const std::string by = patched_by(d - back);
                    if (by.rfind("jmp to ", 0) == 0) r.live_by = "call redirected to " + by.substr(7);
                    at = d - back;
                    break;
                }
            }
            if (readable(at, sizeof r.live_bytes)) {
                std::memcpy(r.live_bytes, reinterpret_cast<const void*>(at), sizeof r.live_bytes);
                r.live_at = at;
            }
        }
    }

    bool symbol(std::string_view name, uintptr_t* out) const {
        if (!name.empty() && name[0] == '@') return false;
        auto it = symbols_.find(std::string(name));
        if (it == symbols_.end() || !it->second.ok) return false;
        if (out) *out = static_cast<uintptr_t>(it->second.value);
        return true;
    }
    bool constant(std::string_view name, int64_t* out) const {
        auto it = constants_.find(std::string(name));
        if (it == constants_.end() || !it->second.ok) return false;
        if (out) *out = it->second.value;
        return true;
    }
    // "sig/<symbol>" is a feature by itself for every described symbol: on when the symbol resolved and its
    // descriptor fits the function's code.
    const SigDef* sig_feature(std::string_view name) const {
        if (name.substr(0, kSigFeature.size()) != kSigFeature) return nullptr;
        auto it = sigs_.find(name.substr(kSigFeature.size()));
        return it == sigs_.end() ? nullptr : &it->second;
    }
    bool feature(std::string_view name) const {
        if (!held_.empty() && held_.find(name) != held_.end()) return false;  // the build record holds it (set_holds)
        if (session_.find(name, nullptr)) return false;                        // kiln.hooks refused its entry detour
        if (const SigDef* d = sig_feature(name)) return d->status == SigStatus::Match;
        // "qualified/<name>[/<value>]" (sigdb.h): a feature on, not held, and measured on the running build (its
        // definition or the build record says so); a name that is no feature, qualified by the build record; a value, one
        // of the record entry's "with" values, exactly
        if (name.substr(0, kQualifiedFeature.size()) == kQualifiedFeature) {
            const std::string_view base = name.substr(kQualifiedFeature.size());
            if (base.empty() || base.substr(0, kQualifiedFeature.size()) == kQualifiedFeature) return false;
            std::string_view qname = base, value;
            bool has_value = false;
            if (!defines_feature(base)) {
                if (const size_t slash = base.find('/'); slash != std::string_view::npos) {
                    qname = base.substr(0, slash);
                    value = base.substr(slash + 1);
                    has_value = true;
                    if (qname.empty() || value.empty()) return false;
                }
            }
            if (defines_feature(qname) && !feature(qname)) return false;
            if (!has_value) return qualified(qname, nullptr);
            const auto it = record_qualified_.find(qname);
            return it != record_qualified_.end() &&
                   std::find(it->second.with.begin(), it->second.with.end(), value) != it->second.with.end();
        }
        auto it = feature_ok_.find(name);
        return it != feature_ok_.end() && it->second;
    }
    // A feature of these definitions: one of their features, or "sig/<symbol>" of a described symbol.
    bool defines_feature(std::string_view name) const {
        if (sig_feature(name)) return true;
        return std::any_of(features_.begin(), features_.end(), [&](const FeatureDef& f) { return f.name == name; });
    }
    // The build record's holds (sigdb.h set_holds): feature -> reason. Set once at boot, before any reader.
    std::vector<BuildHold> set_holds(const std::vector<BuildHold>& holds) {
        held_.clear();
        std::vector<BuildHold> applied;
        for (const BuildHold& h : holds) {
            if (!defines_feature(h.name)) {
                if (!h.capability)
                    KLOG_W("hold: the build record holds feature %s, which is no feature of this side's definitions; "
                           "ignored", h.name.c_str());
                continue;
            }
            if (!held_.emplace(h.name, h.reason).second) continue;  // build_holds names each once; the first stays
            if (h.capability)
                KLOG_W("hold: the build record holds capability %s, which is a sigdb feature; held as a feature",
                       h.name.c_str());
            applied.push_back({h.name, h.reason, false});
        }
        return applied;
    }
    bool held(std::string_view name, std::string* reason) const {
        const auto it = held_.find(name);
        if (it == held_.end()) return session_.find(name, reason);
        if (reason) *reason = it->second;
        return true;
    }
    // The symbols (not probes) resolved to exactly `a`, by name.
    std::vector<std::string> names_at(uintptr_t a) const {
        std::vector<std::string> v;
        for (auto& [n, r] : symbols_)
            if (r.ok && n[0] != '@' && static_cast<uintptr_t>(r.value) == a) v.push_back(n);
        return v;
    }
    // Session holds (sigdb.h hold_at) for these definitions: every feature naming one of `symbols`, and "sig/<symbol>" of
    // each described one. Returns the names newly held (a name held already keeps its first reason).
    std::vector<std::string> hold_symbols(const std::vector<std::string>& symbols, const std::string& reason) {
        auto named = [&](const std::string& s) { return std::find(symbols.begin(), symbols.end(), s) != symbols.end(); };
        std::vector<std::string> names;
        for (const FeatureDef& f : features_)
            if (std::any_of(f.symbols.begin(), f.symbols.end(), named)) names.push_back(f.name);
        for (auto& [n, d] : sigs_)
            if (named(n)) names.push_back(std::string(kSigFeature) + n);
        return session_.add(names, reason);
    }
    // The build record's "qualified" (sigdb.h set_qualifications): name -> its entry. Set once at boot, before any
    // reader. A name with '/' is no record qualification (qualified/<name>/<value> splits at the first one).
    void set_qualifications(const std::vector<BuildQualification>& qualifications) {
        record_qualified_.clear();
        for (const BuildQualification& q : qualifications)
            if (!q.name.empty() && q.name.find('/') == std::string::npos) record_qualified_.emplace(q.name, q);
    }
    // The measured-build qualification of a feature (sigdb.h qualified). A feature defined twice is judged by its last
    // definition, as resolve() does.
    bool qualified(std::string_view feature, std::string* why) const {
        const FeatureDef* def = nullptr;
        for (const FeatureDef& f : features_)
            if (f.name == feature) def = &f;
        auto no = [&](std::string text) {
            if (why) *why = std::move(text);
            return false;
        };
        // the values a definition measured on this exe: each resolved to exactly that
        const auto measured = [&](const QualBuild& b) {
            for (const auto& [n, want] : b.constants) {
                int64_t got = 0;
                if (!constant(n, &got)) return no(n + " did not resolve");
                if (got != want) {
                    char text[64];
                    std::snprintf(text, sizeof text, " is %#llx, not the %#llx measured on this build",
                                  static_cast<unsigned long long>(got), static_cast<unsigned long long>(want));
                    return no(n + text);
                }
            }
            return true;
        };
        // the build record of the running exe (set_qualifications): as if the definition listed this build. Where the
        // definition does list this exe, its measured values still have to hold: a record never overrides a measurement
        if (record_qualified_.find(feature) != record_qualified_.end()) {
            const QualBuild* listed = nullptr;
            if (def && def->has_qualification)
                for (const QualBuild& q : def->qualification)
                    if (q.sha256 == image().sha256) listed = &q;
            return !listed || measured(*listed);
        }
        if (!def && !defines_feature(feature))
            return no(std::string(feature) + " is not qualified on this game build (its build record does not list it)");
        if (!def) return no(std::string(feature) + " is not defined");
        if (!def->has_qualification) return no(std::string(feature) + " names no build it was measured on");
        if (def->qualification.empty()) return no(std::string(feature) + "'s measured-build qualification is malformed");
        const QualBuild* b = nullptr;
        std::string builds;
        for (const QualBuild& q : def->qualification) {
            if (q.sha256 == image().sha256) b = &q;
            builds += (builds.empty() ? "" : ", ") +
                      (q.steam_build ? std::to_string(q.steam_build) : q.sha256.substr(0, 8));
        }
        if (!b)
            return no(std::string(feature) + " is measured on game build" + (def->qualification.size() > 1 ? "s " : " ") +
                      builds + " only; this game is another build");
        return measured(*b);
    }
    std::vector<std::string> feature_names() const {
        std::vector<std::string> v;
        for (auto& f : features_) v.push_back(f.name);
        for (auto& [n, d] : sigs_) v.push_back(std::string(kSigFeature) + n);
        return v;
    }
    std::vector<std::string> failed_features() const {
        std::vector<std::string> v;
        for (auto& [n, ok] : feature_ok_)
            if (!ok || held_.count(n) || session_.find(n, nullptr)) v.push_back(n);
        for (auto& [n, d] : sigs_) {
            const std::string f = std::string(kSigFeature) + n;
            if (d.status != SigStatus::Match || held_.count(f) || session_.find(f, nullptr)) v.push_back(f);
        }
        return v;
    }
    double ms() const { return ms_; }

    // The first piece of `feature` that did not resolve (see sigdb.h). A feature defined twice is judged by its last
    // definition, as resolve() does (feature_ok_ keeps the last one).
    bool feature_problem(std::string_view feature, std::string* name, std::string* text, bool* is_constant) const {
        if (const SigDef* d = sig_feature(feature)) {
            if (d->status == SigStatus::Match) return false;
            if (name) *name = std::string(feature.substr(kSigFeature.size()));
            if (text) *text = d->status == SigStatus::Bad ? "the descriptor is malformed: " + d->note : d->note;
            if (is_constant) *is_constant = false;
            return true;
        }
        const FeatureDef* def = nullptr;
        for (const FeatureDef& f : features_)
            if (f.name == feature) def = &f;
        if (!def) return false;
        const auto ok = feature_ok_.find(def->name);
        if (ok != feature_ok_.end() && ok->second) return false;
        auto take = [&](const std::string& n, const std::map<std::string, Resolved>& from, bool constant) {
            const auto it = from.find(n);
            if (it != from.end() && it->second.ok) return false;
            if (name) *name = n;
            if (text) *text = it == from.end() ? "not defined" : it->second.error.empty() ? "unresolved" : it->second.error;
            if (is_constant) *is_constant = constant;
            return true;
        };
        for (const std::string& s : def->symbols)
            if (take(s, symbols_, false)) return true;
        for (const std::string& c : def->constants)
            if (take(c, constants_, true)) return true;
        return false;
    }

    void summarize(FragmentSummary& s) const {
        s.ms = ms_;
        for (auto& [n, r] : symbols_) {
            if (!n.empty() && n[0] == '@') continue;
            ++s.symbols;
            if (r.ok) ++s.symbols_ok;
            else s.problems.push_back(n + ": " + (r.error.empty() ? "unresolved" : r.error));
        }
        for (auto& [n, r] : constants_) {
            ++s.constants;
            if (r.ok) ++s.constants_ok;
            else s.problems.push_back(n + ": " + (r.error.empty() ? "unresolved" : r.error));
        }
        for (auto& [n, ok] : feature_ok_) {
            ++s.features;
            if (ok) ++s.features_ok;
        }
    }

    // definitions: what the core's load did with the <side>.d files (load_definitions), or null (a fragment's report)
    void write_report(const std::filesystem::path& file, const json& definitions = nullptr) const {
        json doc;
        doc["kiln"] = std::string(kVersion);
        doc["exe_sha256"] = image().sha256;
        doc["codeview"] = image().codeview;
        doc["resolve_ms"] = ms_;
        {
            json c;
            c["source"] = g_code.view.disk ? "disk" : "live";
            c["note"] = g_code.note;
            if (g_code.view.disk) {
                c["base_relocations_applied"] = g_code.fixups;
                c["live_differs_bytes"] = g_code.live_diff_bytes;
                c["live_differs_runs"] = g_code.runs.size();
                c["live_patched_in_place"] = g_code.in_place.sites;
                json at = json::array();
                for (uint32_t off : g_code.in_place.first) at.push_back(hex(int64_t{g_code.text_rva} + off));
                c["live_patched_in_place_at"] = at;
            }
            json hooked = json::array();
            for (auto& [n, r] : symbols_)
                if (r.live_diff) hooked.push_back(n);
            c["live_differs_symbols"] = hooked;
            doc["code"] = c;
        }
        for (auto& [n, r] : symbols_) {
            json j;
            j["ok"] = r.ok;
            if (r.ok && n[0] != '@') j["rva"] = hex(r.value - static_cast<int64_t>(image().base));
            if (!r.source.empty()) j["source"] = r.source;
            if (!r.error.empty()) j["error"] = r.error;
            if (r.live_diff) j["live"] = {{"differs_at", hex(static_cast<int64_t>(r.live_diff - image().base))},
                                          {"by", r.live_by}};
            doc["symbols"][n] = j;
        }
        for (auto& [n, r] : constants_) {
            json j;
            j["ok"] = r.ok;
            if (r.ok) j["value"] = hex(r.value);
            if (!r.source.empty()) j["source"] = r.source;
            if (!r.error.empty()) j["error"] = r.error;
            doc["constants"][n] = j;
        }
        for (auto& [n, ok] : feature_ok_) doc["features"][n] = ok;
        // the build record's holds (set_holds): "features" above stay what resolved (build_record.py collect compares
        // them with the offline resolve); what the record keeps off is here, with its reason
        for (auto& [n, why] : held_) doc["held"][n] = why;
        for (auto& [n, why] : session_.all())  // the session's (hold_at), when the report is written after one
            if (!held_.count(n)) doc["held"][n] = why;
        // the build record's "qualified" (set_qualifications): what it qualifies on this exe, with the values
        for (auto& [n, q] : record_qualified_) {
            json j;
            j["level"] = q.level;
            if (!q.with.empty()) j["with"] = q.with;
            doc["qualified"][n] = j;
        }
        for (auto& [n, d] : sigs_) {
            json j;
            j["status"] = sig_status_name(d.status);
            if (!d.note.empty()) j["text"] = d.note;
            if (!d.fingerprint.empty()) j["fingerprint"] = json::parse(d.fingerprint, nullptr, false);
            doc["sigs"][n] = j;
        }
        for (auto& [n, d] : sites_) {
            json j;
            j["status"] = sig_status_name(d.status);
            if (!d.note.empty()) j["text"] = d.note;
            if (!d.fingerprint.empty()) j["fingerprint"] = json::parse(d.fingerprint, nullptr, false);
            doc["sites"][n] = j;
        }
        if (!definitions.is_null()) doc["definitions"] = definitions;
        std::ofstream out(file, std::ios::trunc);
        out << doc.dump(2) << '\n';
    }

    void log_unresolved() const {
        for (auto& [n, r] : symbols_)
            if (r.live_diff)
                KLOG_I("sigdb: %s %s matched on the file's code; its live bytes differ at rva 0x%llx (%s): hooked or "
                       "patched by someone else",
                       n[0] == '@' ? "probe" : "symbol", n.c_str(),
                       static_cast<unsigned long long>(r.live_diff - image().base), r.live_by.c_str());
        for (auto& [n, r] : symbols_)
            if (!r.ok && n[0] != '@') KLOG_W("sigdb: symbol %s unresolved: %s", n.c_str(), r.error.c_str());
        for (auto& [n, r] : constants_)
            if (!r.ok) KLOG_W("sigdb: constant %s unresolved: %s", n.c_str(), r.error.c_str());
    }

    size_t symbol_count_ok() const {
        size_t n = 0;
        for (auto& [k, r] : symbols_) if (r.ok) ++n;
        return n;
    }
    size_t symbol_count() const { return symbols_.size(); }
    // kiln.hooks v2: the first symbol (alphabetical) whose address is `a`; "" when none.
    std::string name_at(uintptr_t a) const {
        for (auto& [n, r] : symbols_)
            if (r.ok && n[0] != '@' && static_cast<uintptr_t>(r.value) == a) return n;
        return {};
    }
    // kiln.hooks v2: every resolved symbol whose live bytes differed from the file's when it was resolved.
    void collect_live_diffs(std::vector<LiveDiff>& out) const {
        for (auto& [n, r] : symbols_) {
            if (!r.ok || !r.live_diff || n[0] == '@') continue;
            LiveDiff d;
            d.symbol = n;
            d.address = static_cast<uintptr_t>(r.value);
            d.at = r.live_at;
            d.bytes_ok = r.live_at != 0;
            std::memcpy(d.bytes, r.live_bytes, sizeof d.bytes);
            d.by = r.live_by;
            out.push_back(std::move(d));
        }
    }
    size_t live_differs_count() const {
        size_t n = 0;
        for (auto& [k, r] : symbols_) if (r.live_diff) ++n;
        return n;
    }
    size_t const_count_ok() const {
        size_t n = 0;
        for (auto& [k, r] : constants_) if (r.ok) ++n;
        return n;
    }
    size_t const_count() const { return constants_.size(); }

private:
    static constexpr std::string_view kSigFeature = "sig/";
    static constexpr std::string_view kQualifiedFeature = "qualified/";
    const Resolver* parent_;
    std::map<std::string, SigDef, std::less<>> sigs_;
    std::map<std::string, SiteDef> sites_;
    std::set<std::string> inline_sigs_;  // sigs_ names whose descriptor came in the symbol's own entry
    std::set<std::string> inline_sites_;  // sites_ names whose contract came in the symbol's own entry
    hooks::fp::Structs structs_;
    std::map<std::string, SymbolDef> defs_;
    std::set<std::string> release_names_;
    std::map<std::string, ConstDef> const_defs_;
    std::vector<FeatureDef> features_;
    std::map<std::string, Resolved> symbols_;
    std::map<std::string, Resolved> constants_;
    std::map<std::string, bool, std::less<>> feature_ok_;
    std::map<std::string, std::string, std::less<>> held_;  // the build record's holds: feature -> reason (set_holds)
    // The session's holds (hold_at): feature -> reason. Added on any thread at any time, so guarded, unlike held_ (set
    // once at boot, before any reader). Moves with the resolver.
    struct SessionHeld {
        mutable std::mutex mutex;
        std::atomic<bool> any{false};
        std::map<std::string, std::string, std::less<>> reasons;

        SessionHeld() = default;
        // A copy (load_overlay's trial resolver) carries the holds so far; the trial is moved back when it loads.
        SessionHeld(const SessionHeld& o) {
            std::lock_guard lock(o.mutex);
            reasons = o.reasons;
            any.store(!reasons.empty(), std::memory_order_release);
        }
        SessionHeld(SessionHeld&& o) { take(o); }
        SessionHeld& operator=(SessionHeld&& o) {
            if (this != &o) take(o);
            return *this;
        }
        void take(SessionHeld& o) {
            std::scoped_lock lock(mutex, o.mutex);
            reasons = std::move(o.reasons);
            o.reasons.clear();
            any.store(!reasons.empty(), std::memory_order_release);
            o.any.store(false, std::memory_order_release);
        }
        bool find(std::string_view name, std::string* reason) const {
            if (!any.load(std::memory_order_acquire)) return false;
            std::lock_guard lock(mutex);
            const auto it = reasons.find(name);
            if (it == reasons.end()) return false;
            if (reason) *reason = it->second;
            return true;
        }
        std::vector<std::string> add(const std::vector<std::string>& names, const std::string& reason) {
            std::vector<std::string> added;
            std::lock_guard lock(mutex);
            for (const std::string& n : names)
                if (reasons.emplace(n, reason).second) added.push_back(n);
            if (!reasons.empty()) any.store(true, std::memory_order_release);
            return added;
        }
        std::map<std::string, std::string, std::less<>> all() const {
            std::lock_guard lock(mutex);
            return reasons;
        }
    };
    SessionHeld session_;
    std::map<std::string, BuildQualification, std::less<>> record_qualified_;  // the record's "qualified" (set_qualifications)
    // Captures keyed by strategy tag ("name.find[i]"), overwritten on re-evaluation so a strategy never votes twice.
    struct Capture {
        std::string name;
        bool is_symbol;  // rel32 hole: the absolute target is a symbol address
        int64_t value;
        bool release;
    };
    std::map<std::string, std::vector<Capture>> captures_;
    std::set<std::string> matched_;  // strategy tags already matched (not re-scanned)
    std::map<std::string, std::pair<uintptr_t, size_t>> spans_;  // strategy tag -> live address + length matched
    std::map<std::string, std::vector<const uint8_t*>> prescan_;  // unscoped strategy tag -> hits (during resolve)
    std::map<std::string, int> state_;  // 0 unseen/retry, 2 done (resolved or final-failed)
    std::set<std::string> conflicted_;  // symbols whose own pattern and a capture named two addresses: failed for good
    double ms_ = 0;

    bool address_of(const std::string& name, int64_t* out) const {
        auto it = symbols_.find(name);
        if (it != symbols_.end() && it->second.ok) {
            *out = it->second.value;
            return true;
        }
        return parent_ && parent_->address_of(name, out);
    }

    // Returns true when `name` became resolved on this call (new progress).
    bool try_resolve(const std::string& name, const SymbolDef& def, bool allow_release) {
        if (state_[name] == 2) return false;
        Resolved& r = symbols_[name];
        const bool before = r.ok;
        r.error.clear();
        bool pending_scope = false;  // a strategy is waiting on an unresolved scope symbol
        size_t unique = 0;

        for (size_t i = 0; i < def.find.size(); ++i) {
            const FindSpec& f = def.find[i];
            if (f.release && !allow_release)
                break;
            const std::string tag = name + ".find[" + std::to_string(i) + "]";
            const pe::CodeView& cv = code();
            const uint8_t* begin = cv.scan;
            const uint8_t* end = cv.end();
            if (!f.scope_symbol.empty()) {
                int64_t base = 0;
                if (!address_of(f.scope_symbol, &base)) {
                    pending_scope = true;
                    r.error += (r.error.empty() ? "" : "; ") + tag + ": scope symbol " + f.scope_symbol +
                               " unresolved";
                    continue;
                }
                begin = cv.to_scan(static_cast<uintptr_t>(base));
                if (!begin) {
                    r.error += (r.error.empty() ? "" : "; ") + tag + ": scope symbol " + f.scope_symbol +
                               " is outside .text";
                    continue;
                }
                end = cv.scope_end(begin, f.scope_size);
            }
            if (matched_.count(tag)) {  // already matched in a previous iteration
                ++unique;
                if (!def.probe) {
                    // non-probe resolved earlier would be state 2; reaching here means probe context
                }
                continue;
            }
            const auto pre = f.scope_symbol.empty() ? prescan_.find(tag) : prescan_.end();
            const auto hits = pre != prescan_.end() ? pre->second : scan(f.pattern, begin, end, 2);
            if (hits.size() != 1) {
                r.error += (r.error.empty() ? "" : "; ") + tag + ": " + std::to_string(hits.size()) +
                           (hits.size() > 1 ? "+ matches" : " matches");
                continue;
            }
            if (f.release) {
                const int64_t start = hits[0] - cv.scan;
                if (f.offset < -start || f.offset >= static_cast<int64_t>(cv.size) - start) {
                    r.error += (r.error.empty() ? "" : "; ") + tag + ": override target is outside .text";
                    continue;
                }
                if (!release_operands_agree(f.pattern, hits[0], cv)) {
                    r.error += (r.error.empty() ? "" : "; ") + tag + ": override operand is invalid or disagrees";
                    continue;
                }
            }
            matched_.insert(tag);
            record_captures(f.pattern, hits[0], tag, cv, f.release);
            spans_[tag] = {cv.to_live(hits[0]), f.pattern.bytes.size()};
            ++unique;
            if (!def.probe) {
                r.ok = true;
                r.value = static_cast<int64_t>(cv.to_live(hits[0]) + f.offset);
                r.source = f.release ? "build override: " + tag : tag;
                r.error.clear();
                state_[name] = 2;
                return !before;
            }
        }

        if (def.probe) {
            if (unique == def.find.size()) {
                r.ok = true;
                r.source = std::to_string(unique) + "/" + std::to_string(def.find.size()) + " strategies matched";
                r.error.clear();
                state_[name] = 2;
                return !before;
            }
            // not all matched: keep retrying if any strategy is only waiting on a scope symbol
            if (!pending_scope) {
                r.source = std::to_string(unique) + "/" + std::to_string(def.find.size()) + " strategies matched";
                state_[name] = 2;  // scopes known, still incomplete: a real failure
            }
            return false;
        }

        // non-probe, nothing matched: give up only when no strategy is blocked on a scope symbol
        if (!pending_scope) state_[name] = 2;
        return false;
    }

    // A fallback cannot displace an address the fragment already found. Captures
    // for new branch targets must stay in the executable's code.
    bool release_operands_agree(const Pattern& pattern, const uint8_t* match, const pe::CodeView& cv) const {
        std::map<std::pair<std::string, bool>, int64_t> seen;
        for (const auto& h : pattern.holes) {
            const bool is_symbol = h.kind == Hole::Rel32;
            const auto value = read_hole(h, match, cv.delta());
            auto [prev, inserted] = seen.emplace(std::make_pair(h.name, is_symbol), value);
            if (!inserted && prev->second != value) return false;
            if (is_symbol) {
                int64_t previous;
                if (!cv.to_scan(static_cast<uintptr_t>(value)) ||
                    (address_of(h.name, &previous) && previous != value)) return false;
            } else {
                auto fixed = const_defs_.find(h.name);
                if (fixed != const_defs_.end() && fixed->second.fixed && *fixed->second.fixed != value) return false;
            }
            for (const auto& [tag, caps] : captures_)
                for (const auto& cap : caps)
                    if (cap.name == h.name && cap.is_symbol == is_symbol && cap.value != value)
                        return false;
        }
        return true;
    }

    // `match` points into the scanned bytes (cv): rel32 targets are computed for the live address.
    void record_captures(const Pattern& p, const uint8_t* match, const std::string& tag, const pe::CodeView& cv, bool release) {
        std::vector<Capture>& caps = captures_[tag];
        caps.clear();
        for (const Hole& h : p.holes) {
            // A rel32 capture read through a redirected call measures the hook, not the function: the call site's
            // live operand names a stub or relay outside the image, so the vote disagrees with the pattern (or
            // with a clean capture) and fails a symbol another engine merely hooked. Skip it; the pattern value
            // or an unredirected capture stands. No file view, no redirect, or no E8 before the hole: record
            // exactly as before, so clean stacks resolve byte-identically. Only on the live scan: the file scan
            // reads the file's operand, the function itself, and a symbol named only by captures needs that vote.
            if (h.kind == Hole::Rel32 && !cv.disk && g_code.file_text && h.offset > 0) {
                const size_t start = static_cast<size_t>(match - cv.scan) + h.offset - 1;
                const auto* live = reinterpret_cast<const uint8_t*>(cv.live);
                if (pe::redirected_call_at(g_code.file_text, live, cv.size, start, cv.live, image().base,
                                           image().size, call_lands))
                    continue;
            }
            caps.push_back({h.name, h.kind == Hole::Rel32, read_hole(h, match, cv.delta()), release});
        }
    }

    // Build symbol (rel32) votes from all matched strategies and promote agreeing ones. Returns true if any symbol
    // became newly resolved.
    bool promote_symbol_votes() {
        std::map<std::string, std::vector<Vote>> votes;
        for (auto& [tag, caps] : captures_)
            for (const Capture& c : caps)
                if (c.is_symbol)
                    votes[c.name].push_back({c.value, c.release ? "build override: " + tag : tag});
        bool progress = false;
        for (auto& [name, vs] : votes) {
            Resolved& r = symbols_[name];
            // A disagreement is final. This runs once per pass and once more at the end: a later run used to find the
            // symbol "not resolved" and take the capture after all, which turned a failed cross-check into a pass
            // on the capture's address.
            if (conflicted_.count(name)) continue;
            const bool agree = std::all_of(vs.begin(), vs.end(), [&](const Vote& v) { return v.value == vs[0].value; });
            if (!agree) {
                r.ok = false;
                r.error = "captures disagree";
                conflicted_.insert(name);
                continue;
            }
            if (r.ok) {
                if (r.value != vs[0].value) {
                    r.ok = false;
                    r.error = "pattern and captures disagree (" + hex(r.value - image().base) + " vs " +
                              hex(vs[0].value - image().base) + ")";
                    conflicted_.insert(name);
                }
                continue;
            }
            r.ok = true;
            r.value = vs[0].value;
            r.source = "captured by " + vs[0].source;
            r.error.clear();
            state_[name] = 2;
            progress = true;
        }
        return progress;
    }

    // Since 0.2.0-dev.32.15 (tools/sigport/sigdb_check.py has the same rule offline): every strategy of a resolved symbol
    // that matches exactly once must name the symbol's address, else the symbol is not resolved ("strategies disagree").
    // try_resolve takes the first strategy that matches once and looks no further; a later one is the one in use when
    // the first cannot match (another engine's hook on the function's first bytes while the live code is scanned), so a
    // stale offset in it would show only then, as a hook in the wrong place: a pattern anchored in a function's body
    // keeps matching when a game update changes the length of the code before it. Asked once every symbol and capture is
    // settled, so a scoped strategy is judged whatever the order of the definitions; the failures are applied together
    // (a symbol that fails keeps its address for the judging of a strategy scoped to it). Probes and symbols with one
    // strategy are not judged; nothing is captured or resolved here. The unscoped scans are the prescan's.
    void check_agreement(const pe::CodeView& cv) {
        std::vector<std::pair<std::string, std::string>> failed;
        const int64_t base = static_cast<int64_t>(image().base);
        for (auto& [name, def] : defs_) {
            if (def.probe || def.find.size() < 2) continue;
            const auto it = symbols_.find(name);
            if (it == symbols_.end() || !it->second.ok) continue;
            const int64_t at = it->second.value;
            // A mod symbol's Kiln build overrides (add_overrides) are a fallback, used only when the mod's shipped
            // strategies cannot find it (hooks.md: the mod's unique answer wins): a symbol is judged against the
            // strategies of the kind in use, the mod's own or Kiln's overrides, never one kind against the other.
            const bool via_override = it->second.source.rfind("build override: ", 0) == 0;
            for (size_t j = 0; j < def.find.size(); ++j) {
                const FindSpec& f = def.find[j];
                if (f.release != via_override) continue;
                std::vector<const uint8_t*> hits;
                if (f.scope_symbol.empty()) {
                    const auto pre = prescan_.find(name + ".find[" + std::to_string(j) + "]");
                    hits = pre != prescan_.end() ? pre->second : scan(f.pattern, cv.scan, cv.end(), 2);
                } else {
                    int64_t scope = 0;
                    if (!address_of(f.scope_symbol, &scope)) continue;
                    const uint8_t* begin = cv.to_scan(static_cast<uintptr_t>(scope));
                    if (!begin) continue;
                    hits = scan(f.pattern, begin, cv.scope_end(begin, f.scope_size), 2);
                }
                if (hits.size() != 1) continue;
                const int64_t gives = static_cast<int64_t>(cv.to_live(hits[0]) + f.offset);
                if (gives == at) continue;
                failed.emplace_back(name, "strategies disagree: " + name + " is " + hex(at - base) + ", " + name +
                                              ".find[" + std::to_string(j) + "] gives " + hex(gives - base));
                break;
            }
        }
        for (auto& [name, error] : failed) {
            Resolved& r = symbols_[name];
            r.ok = false;
            r.error = std::move(error);
            conflicted_.insert(name);
        }
    }

    void finalize_constants() {
        std::map<std::string, std::vector<Vote>> votes;
        for (auto& [tag, caps] : captures_)
            for (const Capture& c : caps)
                if (!c.is_symbol) votes[c.name].push_back({c.value, tag});
        std::map<std::string, ConstDef> all = const_defs_;
        for (auto& [name, vs] : votes) all.try_emplace(name);
        for (auto& [name, def] : all) {
            Resolved r;
            auto& vs = votes[name];
            const bool agree = std::all_of(vs.begin(), vs.end(), [&](const Vote& v) { return v.value == vs[0].value; });
            if (!agree) {
                r.error = "captures disagree:";
                for (const Vote& v : vs) r.error += " " + hex(v.value) + "@" + v.source;
            } else if (def.fixed) {
                if (!vs.empty() && vs[0].value != *def.fixed) {
                    r.error = "fixed value " + hex(*def.fixed) + " but captured " + hex(vs[0].value);
                } else {
                    r.ok = true;
                    r.value = *def.fixed;
                    r.source = vs.empty() ? "fixed" : "fixed, confirmed by " + std::to_string(vs.size()) + " captures";
                }
            } else if (vs.empty() || static_cast<int>(vs.size()) < def.min_votes) {
                r.error = std::to_string(vs.size()) + " captures, need " + std::to_string(def.min_votes);
            } else {
                r.ok = true;
                r.value = vs[0].value;
                r.source = std::to_string(vs.size()) + " captures agree";
            }
            constants_[name] = r;
        }
    }
};

// ---- global state ----
std::atomic<uint64_t> g_sig_revision{1};
std::atomic<uint64_t> g_feature_version{1};
Resolver g_core;
bool g_core_loaded = false;
double g_ms = 0;
json g_core_files;  // what load_definitions did with the core's .d files (write_report "definitions")

std::mutex g_frag_mutex;
json g_mod_overrides;  // loaded with the core, guarded by g_frag_mutex
std::map<std::string, std::unique_ptr<Resolver>> g_fragments;  // id -> resolver (core as parent)
std::map<std::string, KilnOwner> g_fragment_owners;            // id -> the owner that loaded it (hold_at), as g_fragments

std::string prefix_of(std::string_view name) {
    const size_t slash = name.find('/');
    return slash == std::string_view::npos ? std::string() : std::string(name.substr(0, slash));
}

json read_mod_overrides(const std::filesystem::path& definitions, const std::string& sha) {
    if (sha.size() != 64 || sha.find_first_not_of("0123456789abcdef") != std::string::npos || !code().disk)
        return {};
    const auto side = definitions.stem();
    const auto file = definitions.parent_path() / "mods" / side / (sha + ".json");
    std::ifstream in(file);
    if (!in) return {};
    try {
        const json doc = json::parse(in);
        if (!doc.at("format").is_number_integer() || doc.at("format") != 1 || doc.at("side") != side.string() ||
            doc.at("exe_sha256") != sha || !doc.at("mods").is_object())
            throw std::runtime_error("unexpected format, side, build or mods table");
        return doc.at("mods");
    } catch (const std::exception& e) {
        KLOG_W("sigdb: mod build overrides ignored: %s", e.what());
        return {};
    }
}

}  // namespace

// A .d file's name as the parts list is matched against it: ASCII lower case (Windows and most FTP hosts do not tell
// File.json from file.json; the list is written in lower case by the release, the files may not be).
static std::string part_key(std::string name) {
    for (char& c : name)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return name;
}

// The release's list of its <side>.d files (<dir>/<side>.parts.json, written by tools/sigport/sides.py wherever a .d
// folder is deployed): {"format": 1, "side": "server", "files": ["abilities.json", ...]}. False when there is no such
// file or it does not read (`why` says which; empty when there is none). `names`: part_key of each name -> the name.
static bool read_parts(const std::filesystem::path& file, std::map<std::string, std::string>* names, std::string* why) {
    std::error_code ec;
    if (!std::filesystem::exists(file, ec)) return false;
    try {
        std::ifstream in(file);
        const json doc = json::parse(in);
        if (!doc.is_object() || doc.value("format", 0) != 1 || !doc.contains("files") || !doc["files"].is_array())
            throw std::runtime_error("not {\"format\": 1, \"files\": [...]}");
        for (const json& n : doc["files"]) {
            if (!n.is_string()) throw std::runtime_error("a file name is not a string");
            names->emplace(part_key(n.get<std::string>()), n.get<std::string>());
        }
        return true;
    } catch (const std::exception& e) {
        *why = e.what();
        names->clear();
        return false;
    }
}

// definitions + <dir>/<stem>.d/*.json into r; false when the definitions file itself does not load. `files` (may be
// null) gets what happened to the .d files, as write_report's "definitions" section.
//
// Leftover files (docs/kiln/dedicated-servers.md "Old Kiln files in kiln/sigdb"): an update by hand over FTP replaces
// files but does not delete the ones the new Kiln no longer has, and an old file that defines a name a new one also
// defines used to cost the later file in name order its definitions from that name on (a whole service's features
// off). Now:
//   - with <stem>.parts.json, the files it lists load. Any other .json there that is not newer than the list is an
//     older install's: ignored, each named in kiln.log, with one line saying how to clean up. One that is newer than
//     the list was put there after it (a file added by hand, a deploy that did not rewrite the list): it loads, with a
//     warning, so a stale list never turns a feature off; a listed file wins every clash with it;
//   - a file that defines a name (symbol, constant, struct, sig, site or feature) the side file or another .d file
//     defines is left out whole (never half loaded): the side file always wins, then a listed file over one that is
//     not, then the newer file (write time), then the later name.
// Write times decide only whether an unlisted file is older than the list and which of two clashing files is newer
// (docs/kiln/dedicated-servers.md says where they mislead, and why a listed file still wins then).
static bool load_definitions(Resolver& r, const std::filesystem::path& definitions, bool log_errors, json* files = nullptr) {
    if (!r.load(definitions, "")) {
        if (log_errors) KLOG_E("sigdb: %s", r.load_error.c_str());
        return false;
    }
    namespace fs = std::filesystem;
    const std::string side = to_utf8(definitions.stem().wstring());
    const std::string where = "kiln/sigdb/" + side + ".d";
    std::vector<fs::path> extra;
    std::error_code ec;
    const auto dir = definitions.parent_path() / (definitions.stem().wstring() + L".d");
    for (auto& e : fs::directory_iterator(dir, ec))
        if (e.path().extension() == L".json" && e.is_regular_file(ec)) extra.push_back(e.path());
    std::sort(extra.begin(), extra.end());

    std::map<std::string, std::string> listed;
    std::string parts_why;
    const fs::path list_file = definitions.parent_path() / (definitions.stem().wstring() + L".parts.json");
    const bool have_list = read_parts(list_file, &listed, &parts_why);
    if (!have_list && !parts_why.empty() && log_errors)
        KLOG_W("sigdb: %s.parts.json does not read (%s): every file in %s loads", side.c_str(), parts_why.c_str(), where.c_str());
    fs::file_time_type list_time = fs::file_time_type::min();
    if (have_list) {
        list_time = fs::last_write_time(list_file, ec);
        if (ec) list_time = fs::file_time_type::max();  // no time to compare with: nothing unlisted counts as newer
    }

    struct Part {
        std::string name;
        json doc;
        fs::file_time_type time;
        bool listed;
    };
    std::vector<Part> parts;
    std::vector<std::string> ignored, added, missing, dropped;
    std::set<std::string> present;
    for (const auto& f : extra) {
        const std::string name = to_utf8(f.filename().wstring());
        present.insert(part_key(name));
        Part p{name, {}, fs::last_write_time(f, ec), !have_list || listed.count(part_key(name)) > 0};
        if (ec) p.time = fs::file_time_type::min();
        if (!p.listed && !(p.time > list_time)) {
            ignored.push_back(name);
            continue;
        }
        Resolver scratch;
        if (!scratch.read_doc(f, &p.doc)) {
            if (log_errors) KLOG_E("sigdb: %s: %s", name.c_str(), scratch.load_error.c_str());
            continue;
        }
        parts.push_back(std::move(p));
    }
    if (have_list)
        for (const auto& [key, n] : listed)
            if (!present.count(key)) missing.push_back(n);

    // a name in two files: the side file keeps it, then a listed file, then the newer file, then the later name
    std::vector<size_t> order(parts.size());
    for (size_t i = 0; i < order.size(); ++i) order[i] = i;
    std::sort(order.begin(), order.end(), [&](size_t a, size_t b) {
        if (parts[a].listed != parts[b].listed) return parts[a].listed;
        return parts[a].time != parts[b].time ? parts[a].time > parts[b].time : parts[a].name > parts[b].name;
    });
    std::map<std::string, size_t> owner;
    std::vector<bool> keep(parts.size(), true);
    for (size_t i : order) {
        std::string clash = r.taken(parts[i].doc);
        if (!clash.empty()) {
            clash += ", as " + side + ".json does";
        } else {
            const std::vector<std::string> names = Resolver::definition_names(parts[i].doc);
            for (const std::string& n : names)
                if (auto it = owner.find(n); it != owner.end()) {
                    clash = n + ", as " + parts[it->second].name + " does";
                    break;
                }
            if (clash.empty())
                for (const std::string& n : names) owner.emplace(n, i);
        }
        if (!clash.empty()) {
            keep[i] = false;
            dropped.push_back(parts[i].name + ": it defines " + clash);
        }
    }
    std::sort(dropped.begin(), dropped.end());
    size_t loaded = 0;
    for (size_t i = 0; i < parts.size(); ++i) {
        if (!keep[i]) continue;
        if (!parts[i].listed) added.push_back(parts[i].name);
        if (r.load_doc(parts[i].doc, "", false)) ++loaded;
        else if (log_errors) KLOG_E("sigdb: %s: %s", parts[i].name.c_str(), r.load_error.c_str());
    }

    if (log_errors) {
        const auto some = [](const std::vector<std::string>& v) {
            std::string s;
            for (size_t i = 0; i < v.size() && i < 5; ++i) s += (i ? ", " : "") + v[i].substr(0, v[i].find(':'));
            if (v.size() > 5) s += " and " + std::to_string(v.size() - 5) + " more";
            return s;
        };
        // what to do about it, by side: a server is updated by hand (or kilnctl), a client by the launcher
        const std::string fix = side == "client"
                                    ? "Repair Kiln in the Kiln Launcher (Runtime), or delete the kiln/sigdb folder and "
                                      "install this Kiln again"
                                    : "Delete the kiln/sigdb folder and upload it again from this Kiln's server pack (or zip)";
        for (const std::string& n : ignored)
            KLOG_W("sigdb: %s/%s ignored: it is not one of this Kiln's files (%s.parts.json), so it is from an older install",
                   where.c_str(), n.c_str(), side.c_str());
        for (const std::string& n : added)
            KLOG_W("sigdb: %s/%s loads although %s.parts.json does not list it: it was put there after the list (by hand, "
                   "or by a deploy that did not write the list); a file of this Kiln's wins over it",
                   where.c_str(), n.c_str(), side.c_str());
        for (const std::string& d : dropped) KLOG_E("sigdb: %s/%s left out", where.c_str(), d.c_str());
        if (!ignored.empty() || !dropped.empty())
            KLOG_E("sigdb: old Kiln files found in %s (%zu file%s from an older install: %s)%s. %s",
                   where.c_str(), ignored.size() + dropped.size(), ignored.size() + dropped.size() == 1 ? "" : "s",
                   some(ignored.empty() ? dropped : ignored).c_str(),
                   dropped.empty() ? ": they are ignored" : ": the files with a name another file has are left out, so their features may be off",
                   fix.c_str());
        if (!missing.empty())
            KLOG_E("sigdb: %zu of this Kiln's files are missing from %s (an upload that did not finish?): %s. The features "
                   "they define are off: %s",
                   missing.size(), where.c_str(), some(missing).c_str(),
                   side == "client" ? "Repair Kiln in the Kiln Launcher (Runtime)"
                                    : "upload the kiln/sigdb folder again from this Kiln's server pack (or zip)");
    }
    if (files)
        *files = {{"side", side},       {"parts_list", have_list}, {"loaded", loaded},     {"ignored", ignored},
                  {"added", added},     {"missing", missing},      {"left_out", dropped}};
    return true;
}

bool check_overlay(const std::filesystem::path& definitions, const std::filesystem::path& file, std::string* why) {
    Resolver probe;
    if (!load_definitions(probe, definitions, false)) {
        if (why) *why = "this Kiln's definitions do not load (" + probe.load_error + ")";
        return false;
    }
    return probe.load_overlay(file, why);
}

bool load_and_resolve(const std::filesystem::path& definitions, const std::filesystem::path& overlay) {
    if (!load_definitions(g_core, definitions, true, &g_core_files)) return false;
    // the active build pack's overlay over the release's definitions (packs.h): checked when the pack was chosen, so a
    // refusal here means the file changed since; the definitions are then refused as a whole (fail closed: safe idle)
    if (!overlay.empty()) {
        std::string why;
        if (!g_core.load_overlay(overlay, &why)) {
            KLOG_E("sigdb: the build pack's definitions overlay %s does not load (%s): no definitions", to_utf8(overlay.wstring()).c_str(),
                   why.c_str());
            return false;
        }
        KLOG_I("sigdb: the build pack's definitions overlay %s is applied over this Kiln's definitions", to_utf8(overlay.wstring()).c_str());
    }

    g_core.resolve();
    ++g_sig_revision;
    g_feature_version.fetch_add(1, std::memory_order_release);
    g_core_loaded = true;
    auto overrides = read_mod_overrides(definitions, image().sha256);
    {
        std::lock_guard lock(g_frag_mutex);
        g_mod_overrides = std::move(overrides);
    }
    g_ms = g_core.ms();
    g_core.log_unresolved();
    // mid-link site contracts that do not hold: their features are off for the session (sigdb.h site_check)
    for (const auto& [at, why] : g_core.failed_sites()) hold_at(at, why, true, 0);
    KLOG_I("sigdb: %zu/%zu symbols, %zu/%zu constants resolved in %.1f ms", g_core.symbol_count_ok(),
           g_core.symbol_count(), g_core.const_count_ok(), g_core.const_count(), g_ms);
    if (g_code.view.disk && g_core.live_differs_count())
        KLOG_I("sigdb: %zu symbols resolved on the file's code whose live bytes differ (hooked first by someone "
               "else; Kiln's hooks chain behind theirs)", g_core.live_differs_count());
    return true;
}

bool symbol(std::string_view name, uintptr_t* out) { return g_core.symbol(name, out); }
bool constant(std::string_view name, int64_t* out) { return g_core.constant(name, out); }
bool feature(std::string_view name) { return g_core.feature(name); }
uint64_t feature_version() { return g_feature_version.load(std::memory_order_acquire); }
std::vector<std::string> features() { return g_core.feature_names(); }
std::vector<std::string> failed_features() { return g_core.failed_features(); }
bool feature_problem(std::string_view feature, std::string* name, std::string* text, bool* is_constant) {
    return g_core.feature_problem(feature, name, text, is_constant);
}
std::vector<BuildHold> set_holds(const std::vector<BuildHold>& holds) {
    auto out = g_core.set_holds(holds);
    g_feature_version.fetch_add(1, std::memory_order_release);
    return out;
}
bool held(std::string_view feature, std::string* reason) { return g_core.held(feature, reason); }
bool function_start(uintptr_t live_addr, std::string* why) { return function_start_in(fp_pdata(), code(), live_addr, why); }
bool same_function(uintptr_t a, uintptr_t b) { return same_function_in(fp_pdata(), a, b); }
SessionHolds hold_at(uintptr_t live_addr, const std::string& reason, bool kiln, KilnOwner owner) {
    SessionHolds out;
    auto logged = [&](const std::vector<std::string>& names) {
        for (const std::string& f : names) KLOG_W("hold: feature %s is off for this session: %s", f.c_str(), reason.c_str());
        return !names.empty();
    };
    if (kiln) {  // Kiln's own link: the core definitions only
        const std::vector<std::string> symbols = g_core.names_at(live_addr);
        if (!symbols.empty() && logged(out.features = g_core.hold_symbols(symbols, reason)))
            g_feature_version.fetch_add(1, std::memory_order_release);
        return out;
    }
    if (!owner) return out;
    // a mod's link: the fragments that owner loaded (a feature names its own definitions' symbols)
    std::lock_guard lock(g_frag_mutex);
    for (auto& [id, res] : g_fragments) {
        const auto o = g_fragment_owners.find(id);
        if (o == g_fragment_owners.end() || o->second != owner) continue;
        const std::vector<std::string> symbols = res->names_at(live_addr);
        if (!symbols.empty() && logged(res->hold_symbols(symbols, reason))) out.fragments.push_back(id);
    }
    if (!out.fragments.empty()) g_feature_version.fetch_add(1, std::memory_order_release);
    return out;
}
bool qualified(std::string_view feature, std::string* why) { return g_core.qualified(feature, why); }
void set_qualifications(const std::vector<BuildQualification>& qualifications) {
    g_core.set_qualifications(qualifications);
    g_feature_version.fetch_add(1, std::memory_order_release);
}
double resolve_ms() { return g_ms; }
void write_report(const std::filesystem::path& file) { g_core.write_report(file, g_core_files); }

bool load_fragment(std::string_view id, const std::filesystem::path& file, const std::filesystem::path& report,
                   FragmentSummary* summary, std::string* error, KilnOwner owner) {
    const std::string prefix = std::string(id) + "/";
    auto res = std::make_unique<Resolver>(&g_core);
    if (!res->load(file, prefix)) {
        if (error) *error = res->load_error;
        return false;
    }
    {
        std::lock_guard lock(g_frag_mutex);
        res->add_overrides(g_mod_overrides, id);
    }
    res->resolve();
    res->log_fragment_sources();
    // the fragment's own site contracts that do not hold: its features naming a symbol there are off for the session
    for (const auto& [at, why] : res->failed_sites()) {
        const std::vector<std::string> held = res->hold_symbols(res->names_at(at), why);
        for (const std::string& f : held) KLOG_W("hold: feature %s is off for this session: %s", f.c_str(), why.c_str());
    }
    if (!report.empty()) res->write_report(report);
    if (summary) res->summarize(*summary);
    std::lock_guard lock(g_frag_mutex);
    g_fragments[std::string(id)] = std::move(res);
    g_fragment_owners[std::string(id)] = owner;
    ++g_sig_revision;
    g_feature_version.fetch_add(1, std::memory_order_release);
    return true;
}

bool unload_fragment(std::string_view id) {
    std::lock_guard lock(g_frag_mutex);
    const bool removed = g_fragments.erase(std::string(id)) != 0;
    g_fragment_owners.erase(std::string(id));
    if (removed) {
        ++g_sig_revision;
        g_feature_version.fetch_add(1, std::memory_order_release);
    }
    return removed;
}

std::vector<FeatureRow> fragment_features(std::string_view id) {
    std::vector<FeatureRow> rows;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(std::string(id));
    if (it == g_fragments.end()) return rows;
    const Resolver& r = *it->second;
    std::vector<std::string> names = r.feature_names();
    std::sort(names.begin(), names.end());
    names.erase(std::unique(names.begin(), names.end()), names.end());
    for (std::string& n : names) {
        FeatureRow row;
        row.ok = r.feature(n);
        if (!row.ok && r.held(n, &row.held)) {
            row.problem = row.held;  // the session holds it (hold_at); a fragment has no record holds
        } else if (!row.ok) {
            std::string name, text;
            bool constant = false;
            row.problem = r.feature_problem(n, &name, &text, &constant)
                ? std::string(constant ? "constant " : "symbol ") + name + ": " + text
                : "not resolved on this game build";
        }
        row.name = std::move(n);
        rows.push_back(std::move(row));
    }
    return rows;
}

bool any_symbol(std::string_view name, uintptr_t* out) {
    if (g_core.symbol(name, out)) return true;
    const std::string pfx = prefix_of(name);
    if (pfx.empty()) return false;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(pfx);
    return it != g_fragments.end() && it->second->symbol(name, out);
}

bool any_constant(std::string_view name, int64_t* out) {
    if (g_core.constant(name, out)) return true;
    const std::string pfx = prefix_of(name);
    if (pfx.empty()) return false;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(pfx);
    return it != g_fragments.end() && it->second->constant(name, out);
}

bool any_feature(std::string_view name) {
    if (g_core.feature(name)) return true;
    const std::string pfx = prefix_of(name);
    if (pfx.empty()) return false;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(pfx);
    return it != g_fragments.end() && it->second->feature(name);
}

std::vector<uintptr_t> scan_code(const Pattern& p, size_t limit) {
    const pe::CodeView& cv = code();
    std::vector<uintptr_t> out;
    for (const uint8_t* h : scan(p, cv.scan, cv.end(), limit)) out.push_back(cv.to_live(h));
    return out;
}

bool hole_value_at(const Pattern& p, uintptr_t live_match, std::string_view name, int64_t* out) {
    return hole_value_in(p, code(), live_match, name, out);
}

bool code_from_disk() { return code().disk; }

void code_patch_map(void* json, const char*) {
    if (!json) return;
    auto& doc = *static_cast<nlohmann::ordered_json*>(json);
    constexpr size_t kRows = 1024;  // Kiln's own hooks, other loaders' (Greeneye: 100+) and patches fit; the total says more
    code();  // the file view is made once
    const Code& c = g_code;
    const ImageInfo& img = image();
    nlohmann::ordered_json out = nlohmann::ordered_json::object();
    if (!c.file_text || !img.text || c.file_size != img.text_size) {
        out["available"] = false;
        out["reason"] = c.note.empty() ? "no file view of the exe's code" : c.note;
        doc["codePatches"] = std::move(out);
        return;
    }
    const uintptr_t live = reinterpret_cast<uintptr_t>(img.text);
    size_t total = 0;
    const auto rows = pe::patch_rows(c.file_text, img.text, c.file_size, c.text_rva, live, img.base, img.size, kRows,
                                     &total, call_lands);
    nlohmann::ordered_json list = nlohmann::ordered_json::array();
    for (const pe::PatchRow& r : rows) {
        nlohmann::ordered_json row;
        const uintptr_t at = img.base + r.rva;
        row["rva"] = hex(int64_t{r.rva});
        row["size"] = r.len;
        if (r.call) {
            const std::string by = patched_by(at);  // follows the call's new target to a module
            row["by"] = by.rfind("jmp to ", 0) == 0 ? "call redirected to " + by.substr(7) : "call redirected (" + by + ")";
            row["called"] = hex(int64_t{r.called_rva});
            if (const std::string s = symbol_name_at(img.base + r.called_rva); !s.empty()) row["calledSymbol"] = s;
        } else {
            row["by"] = patched_by(at);
        }
        if (const std::string s = symbol_name_at(at); !s.empty()) row["symbol"] = s;
        list.push_back(std::move(row));
    }
    out["available"] = true;
    out["total"] = total;
    out["rows"] = std::move(list);
    doc["codePatches"] = std::move(out);
}

// ---- kiln.hooks v2 accessors ----
bool file_bytes(uintptr_t live_addr, uint8_t* out, size_t n) {
    const pe::CodeView& cv = code();
    if (!cv.disk || !out) return false;
    const uint8_t* f = cv.to_scan(live_addr);
    if (!f || n > static_cast<size_t>(cv.end() - f)) return false;
    std::memcpy(out, f, n);
    return true;
}

std::string code_difference_note(uintptr_t address, const uint8_t* file, const uint8_t* live, size_t size, size_t off) {
    const auto& img = image();
    return first_difference_note(file, live, size, address, img.base, img.size,
                                 static_cast<uint32_t>(address - img.base), off,
                                 reinterpret_cast<uintptr_t>(img.text), img.text_size, true);
}

std::string symbol_name_at(uintptr_t live_addr) {
    std::string n = g_core.name_at(live_addr);
    if (!n.empty()) return n;
    std::lock_guard lock(g_frag_mutex);
    for (auto& [id, res] : g_fragments) {
        n = res->name_at(live_addr);
        if (!n.empty()) return n;
    }
    return {};
}

// ---- kiln.hooks typed links ----
uint64_t sig_revision() { return g_sig_revision.load(); }

bool sig(std::string_view symbol, SigInfo* out) {
    if (g_core.sig(symbol, out)) return true;
    const std::string pfx = prefix_of(symbol);
    if (pfx.empty()) return false;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(pfx);
    return it != g_fragments.end() && it->second->sig(symbol, out);
}

bool sig_status(std::string_view symbol, uintptr_t* address, SigStatus* status, std::string* text) {
    if (g_core.sig_status(symbol, address, status, text)) return true;
    const std::string pfx = prefix_of(symbol);
    if (pfx.empty()) return false;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(pfx);
    return it != g_fragments.end() && it->second->sig_status(symbol, address, status, text);
}

bool sig_at(uintptr_t live_addr, SigInfo* out) {
    if (g_core.sig_at(live_addr, out)) return true;
    std::lock_guard lock(g_frag_mutex);
    for (auto& [id, res] : g_fragments)
        if (res->sig_at(live_addr, out)) return true;
    return false;
}

std::vector<std::string> sig_symbols() { return g_core.sig_names(); }
std::string structs_json() { return g_core.structs_json(); }

bool site(std::string_view symbol, SiteInfo* out) {
    if (g_core.site(symbol, out)) return true;
    const std::string pfx = prefix_of(symbol);
    if (pfx.empty()) return false;
    std::lock_guard lock(g_frag_mutex);
    auto it = g_fragments.find(pfx);
    return it != g_fragments.end() && it->second->site(symbol, out);
}
std::vector<std::string> site_symbols() { return g_core.site_names(); }
bool site_check(uintptr_t live_addr, std::string* why, bool kiln, KilnOwner owner) {
    if (kiln) return !g_core.site_failure(live_addr, why);
    if (!owner) return true;
    std::lock_guard lock(g_frag_mutex);
    for (auto& [id, res] : g_fragments) {
        const auto o = g_fragment_owners.find(id);
        if (o != g_fragment_owners.end() && o->second == owner && res->site_failure(live_addr, why)) return false;
    }
    return true;
}

bool fingerprint(uintptr_t live_addr, hooks::fp::Fingerprint* out) {
    const pe::CodeView& cv = code();
    if (!cv.to_scan(live_addr)) return false;
    *out = fingerprint_of(live_addr);
    return true;
}

std::vector<LiveDiff> live_differs() {
    std::vector<LiveDiff> out;
    g_core.collect_live_diffs(out);
    std::lock_guard lock(g_frag_mutex);
    for (auto& [id, res] : g_fragments) res->collect_live_diffs(out);
    return out;
}

}  // namespace kiln::sigdb
