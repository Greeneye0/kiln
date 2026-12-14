// SPDX-License-Identifier: MIT
// kiln.ui: when Kiln's frame cap and DLSS settings step aside for another tool (graphics.cpp; docs/kiln/graphics.md
// "Living next to other tools"). Plain logic on the game folder, no windows.h: host test tests/graphics_test.cpp.
//
// Tools that hook the game's DLSS (NVIDIA's NGX) or its presents for frame generation would fight Kiln's settings, so
// Kiln leaves both to them. Found by files in the game folder (Windows and Wine look names up in any case), the same
// rules the launcher's Graphics card uses (kiln_manage::game::graphics_step_aside):
//   OptiScaler (its DLL, found by its contents: overlay_optiscaler.h)    frame cap and DLSS
//   NVIDIA Streamline: sl.interposer.dll, in the folder or Streamline/   frame cap and DLSS
//   EnshroudedVKFG.ini: a DLSS frame generation mod                       frame cap and DLSS
//   dlsstweaks.ini: DLSSTweaks                                            DLSS
//   nvngx.dll or _nvngx.dll next to the game: another DLSS loader         DLSS
//   AMD FidelityFX or Intel XeSS DLLs (kUpscalerFiles) of another tool    Kiln's upscaler swap
// At run time two more: NGX's own functions already patched by another module (DLSS), and Kiln's overlay hooks off
// (the frame cap lives in Kiln's present hook; both, with the overlay's reason).
// The readout stays: it only reads.
#pragma once
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

#include "sha256.h"

namespace kui::gfx {

enum Aside : uint32_t {
    kAsideOptiScaler = 1u << 0,
    kAsideStreamline = 1u << 1,
    kAsideVkfg = 1u << 2,
    kAsideDlssTweaks = 1u << 3,
    kAsideNvngx = 1u << 4,
    kAsideNgxPatched = 1u << 5,   // NGX's functions patched by another module (run time)
    kAsideOverlayOff = 1u << 6,   // Kiln's overlay hooks are off (KILN_UI_OVERLAY=0, the crash guard, ...)
    kAsideUpscaler = 1u << 7,     // another upscaler tool: AMD FidelityFX or Intel XeSS DLLs next to the game, or the
                                  // game's FSR 3 pass already patched by another module (run time)
};
// The reasons that stop the frame cap too; every reason stops the DLSS settings.
inline constexpr uint32_t kAsideCap = kAsideOptiScaler | kAsideStreamline | kAsideVkfg | kAsideOverlayOff;
inline constexpr uint32_t kAsideDlss = 0x7f;
// What keeps Kiln's upscaler swap (phase B) off: the tools that replace or hook the game's upscaler or its frames, and
// Kiln's Vulkan hooks being off (the swap needs vk.cpp's instance and device hooks). DLSSTweaks and another DLSS loader
// only touch DLSS, which the swap leaves alone.
inline constexpr uint32_t kAsideUpscale = kAsideOptiScaler | kAsideStreamline | kAsideVkfg | kAsideOverlayOff | kAsideUpscaler;
// Upscaler DLLs another tool puts next to the game (AMD's loader looks in the exe's folder before Kiln's): any of them
// there keeps the swap off, so Kiln never runs next to, or loads, another tool's copy. The game's own copies are not
// another tool's (kKnownUpscalerFiles, kGameXessFile below).
inline constexpr const char* kUpscalerFiles[] = {
    "amd_fidelityfx_loader_vk.dll", "amd_fidelityfx_upscaler_vk.dll", "amd_fidelityfx_framegeneration_vk.dll", "amd_fidelityfx_vk.dll",
    "amd_fidelityfx_dx12.dll", "amd_fidelityfx_loader_dx12.dll", "amd_fidelityfx_upscaler_dx12.dll", "libxess.dll", "libxess_dx11.dll",
    "libxess_fg.dll",
};

// (0.2.0-dev.33.1) The copies of kUpscalerFiles Kiln knows by their contents (size and SHA-256): the game's own files. Since
// its 2026-12-01 patch (Steam build 27234833) the game ships Intel's libxess.dll of the XeSS SDK 3.0.2 in its folder and
// loads it by name for its own XeSS option; it is byte for byte the file of Kiln's intel-xess download (vendor_pins.h). A
// file named here with this size and SHA-256 is the game's, whoever put it there: never a reason to step aside. Another
// tool is still found by its other files (OptiScaler's own DLL, libxess_dx11.dll, the FidelityFX DLLs, ...).
// Add an entry when the game ships another upscaler file (its size and SHA-256 from a clean install). Kept equal to the
// launcher's kiln_manage::game::KNOWN_UPSCALER_FILES (crates/kiln-manage/tests/graphics_step_aside.rs).
struct KnownUpscalerFile {
    const char* name;
    uint64_t size;
    const char* sha256;  // 64 lower-case hex digits
};
inline constexpr KnownUpscalerFile kKnownUpscalerFiles[] = {
    // kiln-game-value: kept: the game's own libxess.dll, the file of vendor_pins.h's intel-xess pin; an unknown copy alone
    // still counts as the game's, so a game update of XeSS needs no change here (b-xess review, train-331 review)
    {"libxess.dll", 77795704u, "251659dd84a3e84de67c886a4186e01f3eca49b00641906fe38bb6b807e5d5b7"},  // Intel XeSS SDK 3.0.2
};
// The name the game ships itself. A copy Kiln does not know (the game updated XeSS, or a player swapped in a newer one)
// that sits alone, with no other tool's upscaler file next to it and no OptiScaler (which ships its own libxess.dll), is
// taken for the game's own too, and logged: a
// libxess.dll by itself does nothing to Kiln's swap (Kiln's AMD FSR never loads XeSS; Kiln's XeSS loads its pinned copy
// from kiln/vendor/ by its full path; a tool that hooks the game's FSR 3 pass is caught at run time, upscale.cpp), and a
// game update of XeSS must not turn Kiln's upscaler off for every player. Next to another tool's file it is named too.
inline constexpr const char* kGameXessFile = "libxess.dll";

// How a file of kUpscalerFiles compares with kKnownUpscalerFiles.
enum class Copy {
    known,      // the size and SHA-256 of an entry of its name
    unknown,    // no entry of its name has its size, or the SHA-256 differs
    unchecked,  // an entry has its size, but the contents were not read (`content` false)
};
struct CopyCheck {
    Copy copy = Copy::unknown;
    uint64_t size = 0;
    std::string sha256;  // read only when the size is a known one
};

// The SHA-256 of a file in 64 lower-case hex digits, "" when it cannot be read.
inline std::string file_sha256(const std::filesystem::path& p) {
    std::ifstream in(p, std::ios::binary);
    if (!in) return {};
    Sha256 h;
    std::vector<char> buf(1u << 20);
    while (in) {
        in.read(buf.data(), static_cast<std::streamsize>(buf.size()));
        if (in.gcount() > 0) h.update(buf.data(), static_cast<size_t>(in.gcount()));
    }
    if (in.bad()) return {};
    return h.hex();
}

// `file` (named `name` in kUpscalerFiles) against `known`. The contents are read only when its size is one `known` has for
// that name and `content` is true: at most once per game start (graphics_start), never per frame or per settings read.
inline CopyCheck check_copy(const std::filesystem::path& file, const char* name, bool content, const KnownUpscalerFile* known, size_t n) {
    CopyCheck out;
    std::error_code ec;
    out.size = static_cast<uint64_t>(std::filesystem::file_size(file, ec));
    if (ec) return out;
    bool sized = false;
    for (size_t i = 0; i < n; ++i) sized |= std::string(known[i].name) == name && known[i].size == out.size;
    if (!sized) return out;
    if (!content) {
        out.copy = Copy::unchecked;
        return out;
    }
    out.sha256 = file_sha256(file);
    for (size_t i = 0; i < n; ++i)
        if (std::string(known[i].name) == name && known[i].size == out.size && !out.sha256.empty() && out.sha256 == known[i].sha256)
            out.copy = Copy::known;
    return out;
}

// The tool's name for the log and the settings page.
inline const char* aside_name(uint32_t bit) {
    switch (bit) {
        case kAsideOptiScaler: return "OptiScaler";
        case kAsideStreamline: return "NVIDIA Streamline (a frame generation mod)";
        case kAsideVkfg: return "a DLSS frame generation mod (EnshroudedVKFG.ini)";
        case kAsideDlssTweaks: return "DLSSTweaks";
        case kAsideNvngx: return "another DLSS loader (nvngx.dll next to the game)";
        case kAsideNgxPatched: return "another module that patched NVIDIA's DLSS functions";
        case kAsideOverlayOff: return "Kiln's overlay hooks being off";
        case kAsideUpscaler: return "another upscaler tool (FidelityFX or XeSS files next to the game)";
        default: return "?";
    }
}

// "OptiScaler, DLSSTweaks" for the bits set (lowest first).
inline std::string aside_names(uint32_t bits) {
    std::string out;
    for (uint32_t b = 1; b && b <= kAsideUpscaler; b <<= 1) {
        if (!(bits & b)) continue;
        if (!out.empty()) out += ", ";
        out += aside_name(b);
    }
    return out;
}

struct AsideFiles {
    uint32_t bits = 0;
    std::vector<std::string> files;  // what was found, relative to the game folder ("Streamline/sl.interposer.dll")
    std::vector<std::string> upscaler;  // the upscaler files of another tool that set kAsideUpscaler (also in `files`)
    std::vector<std::string> game_own;  // upscaler files Kiln knows as the game's own (kKnownUpscalerFiles): no reason
    std::string xess_alone;             // a kGameXessFile with no other tool's upscaler file (nor OptiScaler) next to it,
                                        // taken for the game's own (not read): "libxess.dll (N bytes[, the size of the
                                        // copy the game ships][, SHA-256 x])"
    bool xess_alone_sized = false;      // its size is that of a copy in kKnownUpscalerFiles
};

// The game folder's files. `optiscaler` / `streamline`: what the overlay guard found at start (overlay_guard.cpp: its
// OptiScaler check reads the DLL's contents; its Streamline check also counts a loaded sl.interposer.dll). `content`:
// read the upscaler files whose size is a known one (check_copy) when another upscaler file is next to them (they decide
// only which files are named then: a libxess.dll alone is no reason whatever its contents, so 78 MB are not read on
// every start, as the launcher's game::graphics_step_aside); graphics_start asks it only when an upscaler other than the
// game's own is chosen (the swap is all kAsideUpscaler stops). `known`/`n`: the copies Kiln knows (the tests' own).
inline AsideFiles detect_aside_files(const std::filesystem::path& game, bool optiscaler, bool streamline, bool content = true,
                                     const KnownUpscalerFile* known = kKnownUpscalerFiles,
                                     size_t n = sizeof kKnownUpscalerFiles / sizeof kKnownUpscalerFiles[0]) {
    AsideFiles out;
    if (optiscaler) out.bits |= kAsideOptiScaler;
    if (streamline) out.bits |= kAsideStreamline;
    if (game.empty()) return out;
    auto has = [&](const std::filesystem::path& rel) {
        std::error_code ec;
        if (!std::filesystem::is_regular_file(game / rel, ec)) return false;
        const auto u = rel.generic_u8string();
        out.files.emplace_back(u.begin(), u.end());
        return true;
    };
    if (has("sl.interposer.dll") | has(std::filesystem::path("Streamline") / "sl.interposer.dll")) out.bits |= kAsideStreamline;
    if (has("EnshroudedVKFG.ini")) out.bits |= kAsideVkfg;
    if (has("dlsstweaks.ini")) out.bits |= kAsideDlssTweaks;
    if (has("nvngx.dll") | has("_nvngx.dll")) out.bits |= kAsideNvngx;
    // the upscaler DLLs: the game's own copies are no reason; any other tool's file is (and names an unknown libxess.dll
    // next to it too, as OptiScaler does: it ships its own); a libxess.dll alone is taken for the game's own, and its
    // contents are not read
    std::vector<const char*> present;
    for (const char* f : kUpscalerFiles) {
        std::error_code ec;
        if (std::filesystem::is_regular_file(game / f, ec)) present.push_back(f);
    }
    const auto is_xess = [](const char* f) { return std::string(f) == kGameXessFile; };
    bool others = optiscaler;
    for (const char* f : present) others |= !is_xess(f);
    struct Found {
        const char* name;
        CopyCheck check;
    };
    std::vector<Found> found;
    for (const char* f : present) found.push_back({f, check_copy(game / f, f, content && others, known, n)});
    bool tool = optiscaler;
    for (const auto& f : found) tool |= f.check.copy != Copy::known && !is_xess(f.name);
    for (const auto& f : found) {
        if (f.check.copy == Copy::known) {
            out.game_own.emplace_back(f.name);
        } else if (!tool && is_xess(f.name)) {
            out.xess_alone_sized = f.check.copy == Copy::unchecked;
            out.xess_alone = std::string(f.name) + " (" + std::to_string(f.check.size) + " bytes" +
                             (out.xess_alone_sized ? ", the size of the copy the game ships" : "") +
                             (f.check.sha256.empty() ? std::string() : ", SHA-256 " + f.check.sha256) + ")";
        } else {
            out.files.emplace_back(f.name);
            out.upscaler.emplace_back(f.name);
            out.bits |= kAsideUpscaler;
        }
    }
    return out;
}

// x64 code that jumps away at its first instruction (jmp rel32, jmp rel8, jmp [rip+x], mov rax/r11,imm64 + jmp): a hook
// somebody else put on a function before Kiln. `b`: at least 13 bytes of the function.
inline bool patched_entry(const uint8_t* b) {
    return b[0] == 0xE9 || b[0] == 0xEB || (b[0] == 0xFF && b[1] == 0x25) ||
           (b[0] == 0x48 && b[1] == 0xB8 && b[10] == 0xFF && b[11] == 0xE0) ||
           (b[0] == 0x49 && b[1] == 0xBB && b[10] == 0x41 && b[11] == 0xFF && b[12] == 0xE3);
}

}  // namespace kui::gfx
