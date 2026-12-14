// SPDX-License-Identifier: MIT
// Host test of the upscaler swap's plain logic (phase B): kiln.json "upscaler"/"amdUpscaler" (graphics_settings.h), the
// upscaler tools Kiln steps aside for (graphics_aside.h), the game's FSR description and Kiln's render command, the
// frame time, history and contexts, the status (upscale_logic.h), and the AMD FSR mapping (upscale_amd_map.h).
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

#include "services/kiln_ui.h"

#include "../graphics_aside.h"
#include "../graphics_settings.h"
#include "../upscale_amd_map.h"
#include "../upscale_logic.h"
#include "../upscale_probe_logic.h"
#include "../vendor_pins.h"

using namespace kui;
using namespace kui::upscale;

static int g_checks = 0;
#define CHECK(...)                                                                                   \
    do {                                                                                             \
        ++g_checks;                                                                                  \
        if (!(__VA_ARGS__)) {                                                                        \
            std::fprintf(stderr, "%s:%d: CHECK(%s) failed\n", __FILE__, __LINE__, #__VA_ARGS__);     \
            std::exit(1);                                                                            \
        }                                                                                            \
    } while (0)

static gfx::Settings parse(const char* json, std::vector<std::string>* w = nullptr) {
    return gfx::parse_settings(nlohmann::json::parse(json, nullptr, false, true), w);
}

static void settings() {
    auto s = parse(R"({"graphics": {}})");
    CHECK(s.upscaler == gfx::Upscaler::game && s.amd_pin == gfx::AmdPin::automatic && !s.wants_swap());
    s = parse(R"({"graphics": {"upscaler": "amd", "amdUpscaler": "fsr3"}})");
    CHECK(s.upscaler == gfx::Upscaler::amd && s.amd_pin == gfx::AmdPin::fsr3 && s.wants_swap() && !s.wants_ngx());
    s = parse(R"({"graphics": {"upscaler": "xess"}})");
    CHECK(s.upscaler == gfx::Upscaler::xess && s.amd_pin == gfx::AmdPin::automatic);
    std::vector<std::string> w;
    s = parse(R"({"graphics": {"upscaler": "dlss", "amdUpscaler": 4}})", &w);
    CHECK(s.upscaler == gfx::Upscaler::game && s.amd_pin == gfx::AmdPin::automatic && w.size() == 2);
    CHECK(w[0].find("graphics.upscaler") != std::string::npos && w[1].find("graphics.amdUpscaler") != std::string::npos);
    w.clear();
    s = parse(R"({"graphics": {"upscaler": "AMD"}})", &w);  // the keys are exact (lower case), as the others
    CHECK(s.upscaler == gfx::Upscaler::game && w.size() == 1);
    s = parse(R"({"graphics": {"upscaler": null, "amdUpscaler": null}})");
    CHECK(s.upscaler == gfx::Upscaler::game);
    gfx::Settings bad;
    bad.upscaler = static_cast<gfx::Upscaler>(7);
    bad.amd_pin = static_cast<gfx::AmdPin>(9);
    bad = gfx::clamped(bad);
    CHECK(bad.upscaler == gfx::Upscaler::game && bad.amd_pin == gfx::AmdPin::automatic);
    // the numbers are the ABI's
    CHECK(static_cast<uint32_t>(gfx::Upscaler::amd) == KILN_UI_UPSCALER_AMD && static_cast<uint32_t>(gfx::Upscaler::xess) == KILN_UI_UPSCALER_XESS);
    CHECK(static_cast<uint32_t>(Choice::amd) == KILN_UI_UPSCALER_AMD && static_cast<uint32_t>(AmdPin::fsr3) == KILN_UI_AMD_UPSCALER_FSR3);
    // "fsr4": FSR 4 as an explicit, experimental choice; "auto" runs FSR 3.1 until FSR 4 is confirmed in this game
    s = parse(R"({"graphics": {"upscaler": "amd", "amdUpscaler": "fsr4"}})");
    CHECK(s.amd_pin == gfx::AmdPin::fsr4 && static_cast<uint32_t>(AmdPin::fsr4) == KILN_UI_AMD_UPSCALER_FSR4 &&
          static_cast<uint32_t>(gfx::AmdPin::fsr4) == KILN_UI_AMD_UPSCALER_FSR4);
    gfx::Settings four;
    four.amd_pin = gfx::AmdPin::fsr4;
    CHECK(gfx::clamped(four).amd_pin == gfx::AmdPin::fsr4);
    CHECK(amd_pins_fsr3(AmdPin::automatic) && amd_pins_fsr3(AmdPin::fsr3) && !amd_pins_fsr3(AmdPin::fsr4));
    CHECK(std::string(gfx::upscaler_key(gfx::Upscaler::xess)) == "xess");
    CHECK(std::string(gfx::upscaler_name(gfx::Upscaler::amd)).find("DLSS") == std::string::npos);
}

static void aside(const std::string& tmp) {
    namespace fs = std::filesystem;
    const fs::path game = fs::path(tmp) / "upscale-aside";
    fs::remove_all(game);
    fs::create_directories(game);
    auto a = gfx::detect_aside_files(game, false, false);
    CHECK(a.bits == 0);
    std::ofstream(game / "amd_fidelityfx_upscaler_vk.dll") << "x";
    a = gfx::detect_aside_files(game, false, false);
    CHECK(a.bits == gfx::kAsideUpscaler && a.files.size() == 1);
    CHECK((a.bits & gfx::kAsideUpscale) && !(a.bits & gfx::kAsideDlss) && !(a.bits & gfx::kAsideCap));
    std::ofstream(game / "libxess.dll") << "x";
    a = gfx::detect_aside_files(game, true, false);
    CHECK((a.bits & gfx::kAsideOptiScaler) && (a.bits & gfx::kAsideUpscaler) && a.files.size() == 2);
    CHECK(gfx::aside_names(gfx::kAsideUpscaler).find("upscaler tool") != std::string::npos);
    CHECK((gfx::kAsideUpscale & gfx::kAsideOverlayOff) && !(gfx::kAsideUpscale & gfx::kAsideDlssTweaks) && !(gfx::kAsideUpscale & gfx::kAsideNvngx));
    CHECK(static_cast<uint32_t>(gfx::kAsideUpscaler) == static_cast<uint32_t>(KILN_UI_GFX_ASIDE_UPSCALER));
    fs::remove_all(game);
}

// (0.2.0-dev.33.1) The game's own libxess.dll (since its 2026-12-01 patch) is no other tool's: alone it is taken for the
// game's own whatever its contents (not read: 78 MB on every start would decide nothing; logged with its size); next to
// another tool's upscaler file, Kiln knows the game's copy by size and SHA-256, steps aside for that tool and names an
// unknown libxess.dll too.
static void aside_game_xess(const std::string& tmp) {
    namespace fs = std::filesystem;
    const fs::path game = fs::path(tmp) / "upscale-aside-xess";
    fs::remove_all(game);
    fs::create_directories(game);
    // the allow-list's entry is the file of Kiln's intel-xess download, byte for byte (the game ships the same build)
    bool pinned = false;
    for (const auto& k : gfx::kKnownUpscalerFiles)
        for (const auto& p : vendor::kPins)
            pinned |= std::string(k.name) == p.name && k.size == p.size && std::string(k.sha256) == p.sha256 && std::string(p.component) == "intel-xess";
    CHECK(pinned && std::string(gfx::kGameXessFile) == "libxess.dll");
    // a stand-in for the game's copy: the test's own allow-list knows this file's size and SHA-256
    const std::string game_copy = "the game's libxess.dll";
    std::ofstream(game / "libxess.dll", std::ios::binary) << game_copy;
    Sha256 h;
    h.update(game_copy.data(), game_copy.size());
    const std::string sha = h.hex();
    CHECK(gfx::file_sha256(game / "libxess.dll") == sha && gfx::file_sha256(game / "none.dll").empty());
    const gfx::KnownUpscalerFile known[] = {{"libxess.dll", game_copy.size(), sha.c_str()}};
    // the known copy alone: no step aside, taken for the game's own, and not read (no SHA-256): the size says it is the
    // game's copy's; the same when the swap is not wanted
    CHECK(gfx::check_copy(game / "libxess.dll", "libxess.dll", false, known, 1).copy == gfx::Copy::unchecked);
    const std::string sized = "libxess.dll (" + std::to_string(game_copy.size()) + " bytes, the size of the copy the game ships)";
    auto a = gfx::detect_aside_files(game, false, false, true, known, 1);
    CHECK(a.bits == 0 && a.files.empty() && a.game_own.empty() && a.xess_alone == sized && a.xess_alone_sized);
    a = gfx::detect_aside_files(game, false, false, false, known, 1);
    CHECK(a.bits == 0 && a.files.empty() && a.game_own.empty() && a.xess_alone == sized && a.xess_alone_sized);
    // the known copy next to another tool's file: Kiln steps aside for that tool, and names only its file
    std::ofstream(game / "libxess_dx11.dll") << "x";
    a = gfx::detect_aside_files(game, false, false, true, known, 1);
    CHECK(a.bits == gfx::kAsideUpscaler && a.files == std::vector<std::string>{"libxess_dx11.dll"} && a.upscaler == a.files &&
          a.game_own.size() == 1);
    fs::remove(game / "libxess_dx11.dll");
    // ... and next to OptiScaler (found by its own DLL): the OptiScaler reason only
    a = gfx::detect_aside_files(game, true, false, true, known, 1);
    CHECK(a.bits == gfx::kAsideOptiScaler && a.files.empty() && (a.bits & gfx::kAsideUpscale));
    // an unknown copy of the same size (another build): not known when read; alone it is not read, and taken for the
    // game's own
    std::string other = game_copy;
    other[0] = 'T';
    std::ofstream(game / "libxess.dll", std::ios::binary | std::ios::trunc) << other;
    auto c = gfx::check_copy(game / "libxess.dll", "libxess.dll", true, known, 1);
    CHECK(c.copy == gfx::Copy::unknown && c.size == game_copy.size() && c.sha256.size() == 64 && c.sha256 != sha);
    a = gfx::detect_aside_files(game, false, false, true, known, 1);
    CHECK(a.bits == 0 && a.files.empty() && a.game_own.empty() && a.xess_alone == sized);
    // ... next to another tool's file it is read: named, with the tool's file
    std::ofstream(game / "libxess_fg.dll") << "x";
    a = gfx::detect_aside_files(game, false, false, true, known, 1);
    CHECK(a.bits == gfx::kAsideUpscaler && a.files == (std::vector<std::string>{"libxess.dll", "libxess_fg.dll"}) && a.xess_alone.empty());
    fs::remove(game / "libxess_fg.dll");
    // an unknown copy of another size: not read at all, and no size note
    std::ofstream(game / "libxess.dll", std::ios::binary | std::ios::trunc) << "an OptiScaler-sized libxess.dll";
    c = gfx::check_copy(game / "libxess.dll", "libxess.dll", true, known, 1);
    CHECK(c.copy == gfx::Copy::unknown && c.sha256.empty());
    a = gfx::detect_aside_files(game, false, false, true, known, 1);
    CHECK(a.bits == 0 && !a.xess_alone_sized && a.xess_alone.size() > 7 && a.xess_alone.compare(a.xess_alone.size() - 7, 7, " bytes)") == 0);
    // ... next to OptiScaler (found by its own DLL; it ships its own libxess.dll): not alone, so named with OptiScaler
    a = gfx::detect_aside_files(game, true, false, true, known, 1);
    CHECK(a.bits == (gfx::kAsideOptiScaler | gfx::kAsideUpscaler) && a.files == std::vector<std::string>{"libxess.dll"} && a.xess_alone.empty());
    // an unknown copy next to another tool's file: Kiln steps aside, and names both (the list's order)
    std::ofstream(game / "amd_fidelityfx_dx12.dll") << "x";
    a = gfx::detect_aside_files(game, false, false, true, known, 1);
    CHECK(a.bits == gfx::kAsideUpscaler && a.files == (std::vector<std::string>{"amd_fidelityfx_dx12.dll", "libxess.dll"}) && a.upscaler == a.files &&
          a.xess_alone.empty());
    // with OptiScaler's own reason too, `upscaler` keeps only the upscaler files
    a = gfx::detect_aside_files(game, true, false, true, known, 1);
    CHECK((a.bits & gfx::kAsideOptiScaler) && a.upscaler.size() == 2);
    // the real allow-list (Kiln's own): a tiny libxess.dll is no copy it knows; with the FidelityFX file, both are named
    a = gfx::detect_aside_files(game, false, false);
    CHECK(a.bits == gfx::kAsideUpscaler && a.files.size() == 2 && a.game_own.empty());
    fs::remove(game / "amd_fidelityfx_dx12.dll");
    a = gfx::detect_aside_files(game, false, false);
    CHECK(a.bits == 0 && a.files.empty() && !a.xess_alone.empty());
    fs::remove_all(game);
}

// A description and input struct as the game fills them (B0's values: 960x540 -> 1920x1080).
struct GameFrame {
    uint8_t desc[DescLayout::kDescBytes]{};
    uint8_t in[kInBytes]{};
    DescLayout L;
    template <class T>
    void put(uint8_t* p, int64_t off, T v) { std::memcpy(p + off, &v, sizeof v); }
    GameFrame() {
        for (int r = 0; r < kRoles; ++r) {
            desc[kDescRes[r]] = r == kOutput ? 5 : 3;
            for (int k = 0; k < kHandleBytes; ++k) desc[kDescRes[r] + kDescHandle + k] = in[kInHandle[r] + k] = static_cast<uint8_t>(0x10 * r + k + 1);
        }
        put(desc, L.jitter, -0.25f), put(desc, L.jitter + 4, 0.1667f), put(in, 0, -0.25f), put(in, 4, 0.1667f);
        put(desc, L.render, 960u), put(desc, L.render + 4, 540u), put(in, 0x70, 960u), put(in, 0x74, 540u);
        put(desc, L.prev_render, 960u), put(desc, L.prev_render + 4, 540u);
        put(desc, L.upscale, 1920u), put(desc, L.upscale + 4, 1080u), put(in, 0x80, 1920u), put(in, 0x84, 1080u);
        put(desc, L.near_plane, 0.01f), put(desc, L.far_plane, 10000.0f), put(desc, L.fov, 1.1345f), put(desc, L.exposure, 0.42f);
        put(desc, L.mv_scale, 960.0f), put(desc, L.mv_scale + 4, 540.0f), put(desc, L.frame_ns, int64_t{16'666'667});
        put(desc, L.sharpness, 0.0f);
    }
};

static void description() {
    DescLayout L;
    CHECK(L.sane() && L.extent() == 0x144);
    DescLayout broken = L;
    broken.sharpness = 0x200;
    CHECK(!broken.sane());
    broken = L;
    broken.fov = -1;
    CHECK(!broken.sane());
    GameFrame g;
    const DescValues v = read_desc(g.desc, L);
    CHECK(v.render_w == 960 && v.render_h == 540 && v.upscale_w == 1920 && v.upscale_h == 1080 && v.prev_w == 960);
    CHECK(v.jitter_x == -0.25f && std::fabs(v.jitter_y - 0.1667f) < 1e-6f && v.mv_x == 960.0f && v.mv_y == 540.0f);
    CHECK(v.plane_a == 0.01f && v.plane_b == 10000.0f && v.fov == 1.1345f && v.exposure == 0.42f && v.frame_ns == 16'666'667 && !v.reset);
    CHECK(desc_matches_input(g.in, g.desc, L) == nullptr);
    CHECK(desc_matches_input(nullptr, g.desc, L) == nullptr);
    GameFrame moved;
    moved.desc[kDescRes[kDepth] + kDescHandle] ^= 0xff;  // a build that moved the resources: caught
    CHECK(std::string(desc_matches_input(moved.in, moved.desc, L)) == "depth");
    GameFrame j;
    j.put(j.in, 0, 0.3f);
    CHECK(std::string(desc_matches_input(j.in, j.desc, L)) == "jitter");
    GameFrame o;
    o.put(o.in, 0x80, 1280u);
    CHECK(std::string(desc_matches_input(o.in, o.desc, L)) == "output size");
}

static void command() {
    const KCmd c = make_cmd(kUpscale, 77, 5);
    CHECK(c.size == 32 && c.type == 0xF0 && c.kind == kUpscale && c.seq == 77 && c.slot == 5);
    uint8_t buf[40] = {};
    std::memcpy(buf, &c, sizeof c);
    KCmd out{};
    CHECK(is_kiln_cmd(buf, sizeof buf, &out) && out.seq == 77 && out.slot == 5);
    CHECK(!is_kiln_cmd(buf, 31, nullptr));  // less than a whole command readable
    uint8_t other[32] = {};
    other[2] = 0xF0;  // a type-0xF0 command that is not Kiln's
    CHECK(!is_kiln_cmd(other, sizeof other, nullptr));
    uint8_t tampered[32];
    std::memcpy(tampered, &c, sizeof c);
    tampered[4] ^= 1;  // seq changed: the check fails
    CHECK(!is_kiln_cmd(tampered, sizeof tampered, nullptr));
    uint8_t game[32] = {0x20, 0, 0x2c};  // the game's own command 0x2c
    CHECK(!is_kiln_cmd(game, sizeof game, nullptr));
    CHECK(kCmdType > 0x2e && kCmdType > 0x30);  // above the game's last type on 26430625 (0x2e) and 27054636 (0x30)
    CHECK(chunk_has_room(100, 132) && !chunk_has_room(100, 131) && !chunk_has_room(200, 100));
}

static void frame_values() {
    CHECK(pick_frame_ms(16'666'667, 33.0) == static_cast<float>(16.666667));
    CHECK(pick_frame_ms(0, 12.5) == 12.5f);          // the game's 0 after a world load: Kiln's own
    CHECK(pick_frame_ms(0, 0.2) == 1.0f);            // clamped
    CHECK(pick_frame_ms(-5, 5000.0) == 1000.0f);
    CHECK(std::fabs(pick_frame_ms(0, 0.0) - 16.6667f) < 1e-3f);  // nothing known: 60 fps
    CHECK(pick_frame_ms(2'000'000'000, 20.0) == 20.0f);           // a game value over a second is not used
    float n = 0, f = 0;
    planes(10000.0f, 0.01f, &n, &f);
    CHECK(n == 0.01f && f == 10000.0f);
    planes(0.01f, 10000.0f, &n, &f);
    CHECK(n == 0.01f && f == 10000.0f);
    planes(0.0f, 0.0f, &n, &f);
    CHECK(n > 0 && f > n);
    planes(NAN, 5.0f, &n, &f);
    CHECK(std::isfinite(n) && n > 0 && f > n);
    CHECK(sane_exposure(0.0f) == 1.0f && sane_exposure(0.5f) == 0.5f && sane_exposure(NAN) == 1.0f);
    CHECK(sane_fov(1.1345f) == 1.1345f && sane_fov(0.0f) > 0.5f && sane_fov(70.0f) < 3.0f);
}

static Texture tex(VkFormat f, uint32_t w, uint32_t h, uintptr_t id) {
    Texture t;
    t.image = reinterpret_cast<VkImage>(id);
    t.view = reinterpret_cast<VkImageView>(id + 1);
    t.format = f;
    t.width = w;
    t.height = h;
    t.layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    return t;
}
static Frame b0_frame() {
    Frame f;
    f.color = tex(VK_FORMAT_R16G16B16A16_SFLOAT, 960, 540, 0x1000);
    f.depth = tex(VK_FORMAT_R32_SFLOAT, 960, 540, 0x2000);
    f.motion = tex(VK_FORMAT_R16G16_SNORM, 960, 540, 0x3000);
    f.output = tex(VK_FORMAT_R16G16B16A16_SFLOAT, 1920, 1080, 0x4000);
    f.output.layout = VK_IMAGE_LAYOUT_GENERAL;
    f.reactive = tex(VK_FORMAT_R8_UNORM, 960, 540, 0x5000);
    f.transparency = tex(VK_FORMAT_R8_UNORM, 960, 540, 0x6000);
    f.render_width = 960, f.render_height = 540, f.output_width = 1920, f.output_height = 1080;
    f.jitter_x = -0.25f, f.jitter_y = 0.1667f, f.mv_scale_x = 960, f.mv_scale_y = 540;
    f.frame_ms = 16.6f, f.camera_near = 0.01f, f.camera_far = 10000.0f, f.fov_y = 1.1345f, f.pre_exposure = 0.42f;
    f.cb = reinterpret_cast<VkCommandBuffer>(uintptr_t{0x7000});
    return f;
}

static void frames() {
    std::string d;
    Frame f = b0_frame();
    CHECK(check_frame(f, &d) == nullptr);
    f.depth.format = VK_FORMAT_D32_SFLOAT;  // the first frame's depth (B0)
    CHECK(check_frame(f, &d) == nullptr);
    f = b0_frame();
    f.motion.format = VK_FORMAT_R8G8_UNORM;
    CHECK(check_frame(f, &d) && d.find("motion vectors") != std::string::npos && d.find("VkFormat") != std::string::npos);
    f = b0_frame();
    f.reactive.image = VK_NULL_HANDLE;
    CHECK(check_frame(f, &d) && d.find("reactive mask missing") != std::string::npos);
    f = b0_frame();
    f.render_width = 1000;  // larger than the colour texture
    CHECK(check_frame(f, &d) && d.find("render size") != std::string::npos);
    f = b0_frame();
    f.render_width = 640, f.render_height = 360;  // dynamic resolution inside the texture: fine
    CHECK(check_frame(f, &d) == nullptr);
    f = b0_frame();
    f.output_width = 2560;
    CHECK(check_frame(f, &d) && d.find("output size") != std::string::npos);
    f = b0_frame();
    f.output.format = VK_FORMAT_E5B9G9R9_UFLOAT_PACK32;  // fine as colour, not as a storage output
    CHECK(check_frame(f, &d) && d.find("output") != std::string::npos && color_format_ok(VK_FORMAT_E5B9G9R9_UFLOAT_PACK32));

    // contexts: for the colour texture, the upscale size (the description's) and the output texture
    f = b0_frame();
    const CreateInfo a = context_for(f, AmdPin::automatic);
    CHECK(a.max_render_width == 960 && a.max_render_height == 540 && a.output_width == 1920 && a.output_height == 1080 &&
          a.output_texture_width == 1920 && a.output_texture_height == 1080 && a.ratio == 2.0f && a.color_format == f.color.format);
    CHECK(a.hdr && a.depth_inverted && !a.depth_infinite && a.dynamic_resolution);
    CreateInfo b = a;
    CHECK(same_context(a, b));
    b.amd = AmdPin::fsr3;
    CHECK(!same_context(a, b));
    b = a;
    b.output_width = 1440;
    CHECK(!same_context(a, b));
    CHECK(frame_fits(a, f));
    f.render_width = 640, f.render_height = 360;  // dynamic resolution: the same context
    CHECK(frame_fits(a, f));
    f = b0_frame();
    f.color.width = 1280;
    CHECK(!frame_fits(a, f));
    // the 3D render scale: the upscale size below the output texture (1885x1061 in 1920x1080, B0): its own context
    f = b0_frame();
    f.output_width = 1885, f.output_height = 1061;
    CHECK(!frame_fits(a, f) && check_frame(f, &d) == nullptr);
    const CreateInfo scaled = context_for(f, AmdPin::automatic);
    CHECK(scaled.output_width == 1885 && scaled.output_texture_width == 1920 && frame_fits(scaled, f) && !same_context(a, scaled));

    // history
    HistoryGuard h;
    f = b0_frame();
    CHECK(h.frame(f, 0, false));    // the first frame
    CHECK(!h.frame(f, 0, false));
    CHECK(h.frame(f, 1, false));    // a world load (a gap in FSR frames)
    CHECK(!h.frame(f, 1, false));
    CHECK(h.frame(f, 1, true));     // the game's own reset byte
    f.render_width = 640;           // dynamic resolution: history stays
    CHECK(!h.frame(f, 1, false));
    f.output_width = 1440;          // the output changed
    CHECK(h.frame(f, 1, false));
    h.drop();                       // Fsr3Create
    CHECK(h.frame(f, 1, false) && !h.frame(f, 1, false));
    // a frame the game's FSR 3 upscaled in between (an unusable frame, a command Kiln could not write): the core drops
    // the backend's history, so the next of Kiln's frames does not blend in a picture from before the game's
    CHECK(!h.frame(f, 1, false));
    h.drop();
    CHECK(h.frame(f, 1, false) && !h.frame(f, 1, false));

    CHECK(!retire_due(10, 12) && !retire_due(10, 13) && retire_due(10, 14) && retire_due(0, 4));
}

// Which backend calls the core still makes (upscale_backend.h "Faults"): after a fault none at all (the backend may hold
// a lock: also no needs or device_ready for a later instance or a re-created device); after a session fall-back only
// the calls that free what it holds.
static void calls() {
    const Call all[] = {Call::load, Call::instance_needs, Call::device_needs, Call::device_ready, Call::create, Call::record,
                        Call::reset, Call::tick, Call::destroy, Call::device_lost};
    for (Call c : all) {
        CHECK(may_call(c, false, false));
        CHECK(!may_call(c, true, false) && !may_call(c, true, true));
    }
    CHECK(may_call(Call::destroy, false, true) && may_call(Call::device_lost, false, true) && may_call(Call::tick, false, true));
    CHECK(!may_call(Call::instance_needs, false, true) && !may_call(Call::device_needs, false, true));
    CHECK(!may_call(Call::device_ready, false, true) && !may_call(Call::create, false, true) && !may_call(Call::record, false, true));
    CHECK(!may_call(Call::reset, false, true) && !may_call(Call::load, false, true));
}

static StatusOut st(StatusIn in) { return decide_status(in); }
// A choice changed in the game applies at the next FSR frame, not only at the game's next FSR 3 set-up: the game does
// not set FSR 3 up again for every quality change (SleepyPuppy at native AA, 29.19 beta 1: AMD FSR stayed "ready").
static void latch() {
    const uint32_t game = static_cast<uint32_t>(Choice::game), amd = static_cast<uint32_t>(Choice::amd);
    const uint32_t autop = static_cast<uint32_t>(AmdPin::automatic), fsr3 = static_cast<uint32_t>(AmdPin::fsr3);
    CHECK(!latch_at_frame(false, game, autop, amd, autop));  // no set-up seen yet: the game's first Fsr3Create latches
    CHECK(!latch_at_frame(true, amd, autop, amd, autop));    // nothing changed
    CHECK(latch_at_frame(true, game, autop, amd, autop));    // back to AMD FSR after "the game's own"
    CHECK(latch_at_frame(true, amd, autop, game, autop));    // to the game's own: its FSR 3 at once
    CHECK(latch_at_frame(true, amd, autop, amd, fsr3));      // the FSR 3.1 pin
}

// The readout leads with "Restart the game to use ..." only for a chosen upscaler that runs from the next start.
static void restart_lead() {
    const uint32_t game = static_cast<uint32_t>(Choice::game), amd = static_cast<uint32_t>(Choice::amd), xess = static_cast<uint32_t>(Choice::xess);
    CHECK(restart_to_use(amd, static_cast<uint32_t>(Why::restart)) && restart_to_use(xess, static_cast<uint32_t>(Why::restart)));
    CHECK(!restart_to_use(game, static_cast<uint32_t>(Why::restart)));  // "the game's own": nothing to restart for
    CHECK(!restart_to_use(amd, static_cast<uint32_t>(Why::none)) && !restart_to_use(amd, static_cast<uint32_t>(Why::waiting)) &&
          !restart_to_use(amd, static_cast<uint32_t>(Why::files_missing)));
}

static void status() {
    StatusIn in;
    // "game" chosen, nothing hooked: off, no reason
    auto o = st(in);
    CHECK(o.running == Running::off && o.why == Why::none);
    // AMD chosen while the game runs (no hooks from the start): restart
    in.chosen = Choice::amd;
    o = st(in);
    CHECK(o.running == Running::off && o.why == Why::restart);
    in.aside = KILN_UI_GFX_ASIDE_OPTISCALER;
    CHECK(st(in).why == Why::aside);
    in.aside = 0;
    in.signatures = false;
    CHECK(st(in).why == Why::no_signatures);
    in.signatures = true;
    in.why = Why::unavailable;
    CHECK(st(in).why == Why::unavailable);
    // hooked for AMD, the game not upscaling with FSR 3 now
    in = StatusIn{};
    in.chosen = Choice::amd, in.hooked = true, in.hooked_for = Choice::amd;
    o = st(in);
    CHECK(o.running == Running::not_fsr && o.why == Why::none);
    in.why = Why::files_missing;
    CHECK(st(in).why == Why::files_missing);
    // FSR 3 running, AMD not started (files missing): the game's FSR 3, files missing
    in.fsr_seen = true;
    o = st(in);
    CHECK(o.running == Running::game_fsr3 && o.why == Why::files_missing);
    // no reason of the backend's own, but Kiln never saw the game's device made (its Vulkan hooks came after it): not
    // "waiting" (it would wait for ever), NO_VULKAN
    in.why = Why::none;
    o = st(in);
    CHECK(o.running == Running::game_fsr3 && o.why == Why::no_vulkan);
    in.fsr_seen = false;  // the game not upscaling with FSR 3: nothing to say yet
    CHECK(st(in).running == Running::not_fsr && st(in).why == Why::none);
    in.fsr_seen = true;
    // ready, waiting for the next set-up
    in.device_ready = true;
    o = st(in);
    CHECK(o.running == Running::game_fsr3 && o.why == Why::waiting);
    // running FSR 4
    in.started = true, in.backend_running = Running::amd_fsr4, in.latched = Choice::amd;
    o = st(in);
    CHECK(o.running == Running::amd_fsr4 && o.why == Why::none);
    // the player chose "game" (or pinned another): AMD runs until the next FSR 3 set-up, and the status says so
    in.chosen = Choice::game;
    o = st(in);
    CHECK(o.running == Running::amd_fsr4 && o.why == Why::waiting);
    in.chosen = Choice::xess;  // another backend: from the next start, AMD still runs now
    o = st(in);
    CHECK(o.running == Running::amd_fsr4 && o.why == Why::restart);
    in.chosen = Choice::amd;
    // failed in this session
    in.failed = true, in.why = Why::runtime_failed;
    o = st(in);
    CHECK(o.running == Running::game_fsr3 && o.why == Why::runtime_failed);
    in.why = Why::none;
    CHECK(st(in).why == Why::runtime_failed);
    in.why = Why::fault;
    CHECK(st(in).why == Why::fault);
    // hooked for AMD, the player went back to "game": the game's FSR 3, nothing to say
    in = StatusIn{};
    in.chosen = Choice::game, in.hooked = true, in.hooked_for = Choice::amd, in.fsr_seen = true;
    o = st(in);
    CHECK(o.running == Running::game_fsr3 && o.why == Why::none);
    // the numbers are the ABI's
    CHECK(static_cast<uint32_t>(Running::amd_fsr4) == KILN_UI_UPSCALE_RUN_AMD_FSR4 && static_cast<uint32_t>(Running::xess) == KILN_UI_UPSCALE_RUN_XESS);
    CHECK(static_cast<uint32_t>(Why::restart) == KILN_UI_UPSCALE_WHY_RESTART && static_cast<uint32_t>(Why::no_vulkan) == KILN_UI_UPSCALE_WHY_NO_VULKAN);
    CHECK(static_cast<uint32_t>(Why::waiting) == KILN_UI_UPSCALE_WHY_WAITING && static_cast<uint32_t>(Why::inputs) == KILN_UI_UPSCALE_WHY_INPUTS);
    for (uint32_t w = 1; w <= 14; ++w) {
        const std::string t = why_text(static_cast<Why>(w));
        CHECK(!t.empty() && t.find("DLSS") == std::string::npos && t.find("unlock") == std::string::npos);
    }
    CHECK(std::string(running_name(Running::amd_fsr3)) == "AMD FSR 3.1");
    // the files are downloaded on the launcher's Settings > Graphics card (phase B took them out of the Upscalers preview)
    CHECK(std::string(why_text(Why::files_missing)).find("Settings, Graphics") != std::string::npos);
    for (uint32_t w = 1; w <= 14; ++w) CHECK(std::string(why_text(static_cast<Why>(w))).find("Upscalers") == std::string::npos);

    CHECK(parse_version("4.1.2") == make_version(4, 1, 2) && parse_version("3.1.6") == make_version(3, 1, 6));
    CHECK(parse_version("3.1.6*") == make_version(3, 1, 6) && parse_version("x") == 0 && parse_version(nullptr) == 0);
    CHECK(version_text(make_version(4, 1, 2)) == "4.1.2" && version_text(0).empty());
    char buf[8];
    copy_detail(buf, sizeof buf, "abc");
    CHECK(std::string(buf) == "abc");
    copy_detail(buf, sizeof buf, "abcdefghij");
    CHECK(std::string(buf) == "abcdefg");
    copy_detail(buf, sizeof buf, "abcde\xc3\xa9z");  // a two-byte character at the cut: not split
    CHECK(std::string(buf) == "abcde\xc3\xa9");
    copy_detail(buf, sizeof buf, "abcdef\xc3\xa9");
    CHECK(std::string(buf) == "abcdef");
    // the status struct's layout (kiln_ui.h)
    CHECK(sizeof(KilnUiGraphicsStatus) == KILN_UI_GRAPHICS_STATUS_SIZE_V2 && offsetof(KilnUiGraphicsStatus, upscaler) == KILN_UI_GRAPHICS_STATUS_SIZE_V1);
    CHECK(offsetof(KilnUiGraphicsStatus, upscale_detail) == 120 && sizeof(KilnUiGraphics) == 48 && offsetof(KilnUiGraphics, amd_upscaler) == 44);
}

static bool has_ext(const DeviceNeeds& n, const char* e) {
    for (const auto& x : n.extensions)
        if (x.name == e) return !x.required;
    return false;
}
static const FeatureNeed* need_of(const DeviceNeeds& n, VkStructureType t) {
    for (const auto& f : n.features) {
        VkStructureType s;
        std::memcpy(&s, f.bytes.data(), sizeof s);
        if (s == t) return &f;
    }
    return nullptr;
}

// FSR 4's inputs (29.19 beta 3, SleepyPuppy, RX 9070 XT): FSR 4 dark with the FSR 3 pass's inputs as they are (the game's
// pre-exposure: 0.077 in the world; the game's two masks), not dark through OptiScaler from the game's DLSS path
// (pre-exposure 1, no masks, auto exposure, HDR). So FSR 4 gets pre-exposure 1 and no masks; FSR 3.1 (right as it is,
// beta 1 A/B) keeps the game's. kiln/control/amd undoes each part for an A/B, and kiln.log's set-up line names it.
static void amd_fsr4_inputs() {
    Frame f = b0_frame();
    f.pre_exposure = 0.077f;
    Texture mv = tex(VK_FORMAT_R16G16_SFLOAT, 960, 540, 0x8000);
    const amd::Tuning def{};
    CHECK(!def.changed());
    const ffxDispatchDescUpscale d4 = amd::dispatch(f, mv, false, Running::amd_fsr4, def);
    CHECK(d4.preExposure == 1.0f && d4.reactive.resource == nullptr && d4.transparencyAndComposition.resource == nullptr);
    const ffxDispatchDescUpscale d3 = amd::dispatch(f, mv, false, Running::amd_fsr3, def);
    CHECK(d3.preExposure == 0.077f && d3.reactive.resource == reinterpret_cast<void*>(f.reactive.image) &&
          d3.transparencyAndComposition.resource == reinterpret_cast<void*>(f.transparency.image));
    CHECK(amd::tuning_text(Running::amd_fsr4, def) == "pre-exposure 1, no masks, planes swapped");
    CHECK(amd::tuning_text(Running::amd_fsr3, def) == "pre-exposure from the game, the game's masks");
    // preexposure game|one|auto
    const amd::Tuning pg = amd::parse_tuning("preexposure game\n");
    CHECK(pg.pre_exposure == amd::PreExposure::game && pg.changed());
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr4, pg).preExposure == 0.077f);
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr3, amd::parse_tuning("preexposure one")).preExposure == 1.0f);
    CHECK(!amd::parse_tuning("preexposure auto").changed());
    // reactive / transparency / masks
    const amd::Tuning ron = amd::parse_tuning("reactive on");
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr4, ron).reactive.resource != nullptr &&
          amd::dispatch(f, mv, false, Running::amd_fsr4, ron).transparencyAndComposition.resource == nullptr);
    CHECK(amd::tuning_text(Running::amd_fsr4, ron) == "pre-exposure 1, the game's reactive mask only, planes swapped");
    const amd::Tuning ton = amd::parse_tuning("transparency on");
    CHECK(amd::tuning_text(Running::amd_fsr4, ton) == "pre-exposure 1, the game's transparency mask only, planes swapped");
    const amd::Tuning mon = amd::parse_tuning("masks on"), moff = amd::parse_tuning("masks off");
    CHECK(amd::tuning_text(Running::amd_fsr4, mon) == "pre-exposure 1, the game's masks, planes swapped");
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr3, moff).reactive.resource == nullptr &&
          amd::dispatch(f, mv, false, Running::amd_fsr3, moff).transparencyAndComposition.resource == nullptr);
    // beta 3's FSR 4 inputs, whole: "preexposure game" + "masks on"
    const amd::Tuning beta3 = amd::parse_tuning("preexposure game\nmasks on");
    const ffxDispatchDescUpscale b3 = amd::dispatch(f, mv, false, Running::amd_fsr4, beta3);
    CHECK(b3.preExposure == 0.077f && b3.reactive.resource != nullptr && b3.transparencyAndComposition.resource != nullptr);
    // hdr off
    CreateInfo ci;
    const amd::Tuning ldr = amd::parse_tuning("hdr off");
    CHECK(ldr.hdr_off && ldr.changed());
    CHECK(!(amd::create_flags(ci, ldr) & FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE) && (amd::create_flags(ci) & FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE));
    CHECK(!amd::parse_tuning("hdr on").hdr_off);
    // colour srgb / pq: the create flag and the dispatch's colour flag
    const amd::Tuning srgb = amd::parse_tuning("colour srgb"), pq = amd::parse_tuning("color pq");
    CHECK((amd::create_flags(ci, srgb) & FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE) && !(amd::create_flags(ci) & FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE));
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr4, srgb).flags == FFX_UPSCALE_FLAG_NON_LINEAR_COLOR_SRGB &&
          amd::dispatch(f, mv, false, Running::amd_fsr4, pq).flags == FFX_UPSCALE_FLAG_NON_LINEAR_COLOR_PQ);
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr4, def).flags == 0);
    CHECK(amd::tuning_text(Running::amd_fsr3, srgb) == "pre-exposure from the game, the game's masks, colour said sRGB");
    // several at once, and lines Kiln does not know
    const amd::Tuning many = amd::parse_tuning("exposure one\npreexposure one\nhdr off\nbogus 1\n");
    CHECK(many.exposure == amd::Exposure::one && many.pre_exposure == amd::PreExposure::one && many.hdr_off && many.notes.size() == 1);
}

// The game's pre-exposure over a stretch of frames, for kiln.log (min..max, the last).
static void exposure_range() {
    ExposureRange r;
    CHECK(r.text() == "none");
    r.add(1.0f);
    r.add(0.077f);
    r.add(0.5f);
    CHECK(r.text() == "0.077..1 (last 0.5)");
    r.reset();
    CHECK(r.text() == "none");
    r.add(0.0f);  // the game's 0 (none): shown as it is
    CHECK(r.text() == "0..0 (last 0)");
}

// FSR 4 like OptiScaler's working FSR 4 in this game (0.9.5, "FSR3 w/Dx12", fed from the game's DLSS path; 29.19 beta 3
// report optiscaler-fsr4): no DYNAMIC_RESOLUTION flag (with it FSR 4 runs its dynamic-resolution network, preset 4,
// FSR4ModelSelection.cpp; OptiScaler never sets it, FSR31Feature_VkOn12.cpp 587-620) and, with inverted depth, the two
// camera planes swapped (FSR31Feature_VkOn12.cpp 317-326). FSR 3.1 keeps the game's planes and the flag.
static void amd_fsr4_model() {
    CreateInfo ci;
    const amd::Tuning def{};
    CHECK(!(amd::create_flags(ci, def, Running::amd_fsr4) & FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION));
    CHECK(amd::create_flags(ci, def, Running::amd_fsr3) & FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION);
    CHECK(amd::create_flags(ci, amd::parse_tuning("dynres on"), Running::amd_fsr4) & FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION);
    CHECK(!(amd::create_flags(ci, amd::parse_tuning("dynres off"), Running::amd_fsr3) & FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION));
    CHECK(amd::parse_tuning("dynres on").changed() && !amd::parse_tuning("dynres auto").changed());
    // planes
    Frame f = b0_frame();
    Texture mv = tex(VK_FORMAT_R16G16_SFLOAT, 960, 540, 0x8000);
    const ffxDispatchDescUpscale d4 = amd::dispatch(f, mv, false, Running::amd_fsr4, def);
    CHECK(d4.cameraNear == 10000.0f && d4.cameraFar == 0.01f);
    const ffxDispatchDescUpscale d3 = amd::dispatch(f, mv, false, Running::amd_fsr3, def);
    CHECK(d3.cameraNear == 0.01f && d3.cameraFar == 10000.0f);
    const amd::Tuning pg = amd::parse_tuning("planes game"), ps = amd::parse_tuning("planes swap");
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr4, pg).cameraNear == 0.01f && pg.changed());
    CHECK(amd::dispatch(f, mv, false, Running::amd_fsr3, ps).cameraNear == 10000.0f);
    // the set-up line names both
    CHECK(amd::tuning_text(Running::amd_fsr4, def) == "pre-exposure 1, no masks, planes swapped");
    CHECK(amd::tuning_text(Running::amd_fsr3, def) == "pre-exposure from the game, the game's masks");
    CHECK(amd::flags_text(amd::create_flags(ci, def, Running::amd_fsr4)) == "HDR, inverted depth, auto exposure");
    // what AMD's selection will run, before the context exists: the first of AMD's list unless FSR 3.1 is pinned
    CHECK(amd::expected_running({"4.1.2", "3.1.6", "2.3.4"}, false) == Running::amd_fsr4);
    CHECK(amd::expected_running({"4.1.2", "3.1.6", "2.3.4"}, true) == Running::amd_fsr3);
    CHECK(amd::expected_running({"3.1.6", "2.3.4"}, false) == Running::amd_fsr3);
    CHECK(amd::expected_running({}, false) == Running::off);
}

// More of OptiScaler's pure-Vulkan FSR 4 (FSR31Feature_Vk.cpp, 0.9.5; the 29.19 beta 3 run from 21:17:52 on used the
// same amd_fidelityfx_upscaler_vk.dll 4.1.2 as Kiln), as A/B knobs: its resources are NGX's ReadWrite ones (UAV usage
// on every input, depth always a depth target: FSR31Feature_Vk.cpp:10-41, 461), its maxRenderSize is the display size,
// and it sets five FFX key-values; plus FSR 4's own debug view, to see what FSR 4 makes of the inputs.
static void amd_optiscaler_knobs() {
    Frame f = b0_frame();
    f.depth.format = VK_FORMAT_R32_SFLOAT;  // the game's depth on most frames (fmt 100)
    Texture mv = tex(VK_FORMAT_R16G16_SFLOAT, 960, 540, 0x8000);
    const amd::Tuning def{};
    const ffxDispatchDescUpscale d = amd::dispatch(f, mv, false, Running::amd_fsr4, def);
    CHECK(d.color.description.usage == FFX_API_RESOURCE_USAGE_READ_ONLY && d.depth.description.usage == FFX_API_RESOURCE_USAGE_READ_ONLY);
    const amd::Tuning rw = amd::parse_tuning("usage rw");
    CHECK(rw.usage_rw && rw.changed());
    const ffxDispatchDescUpscale r = amd::dispatch(f, mv, false, Running::amd_fsr4, rw);
    CHECK(r.color.description.usage == FFX_API_RESOURCE_USAGE_UAV && r.motionVectors.description.usage == FFX_API_RESOURCE_USAGE_UAV);
    CHECK(r.depth.description.usage == (FFX_API_RESOURCE_USAGE_UAV | FFX_API_RESOURCE_USAGE_DEPTHTARGET));
    CHECK(r.output.description.usage == FFX_API_RESOURCE_USAGE_UAV && r.output.state == FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
    // debug view: the create flag and the dispatch flag
    CreateInfo ci;
    const amd::Tuning dbg = amd::parse_tuning("debug on");
    CHECK(dbg.debug && (amd::create_flags(ci, dbg, Running::amd_fsr4) & FFX_UPSCALE_ENABLE_DEBUG_VISUALIZATION) &&
          !(amd::create_flags(ci, def, Running::amd_fsr4) & FFX_UPSCALE_ENABLE_DEBUG_VISUALIZATION));
    CHECK((amd::dispatch(f, mv, false, Running::amd_fsr4, dbg).flags & FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW) && !(d.flags & FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW));
    // maxRenderSize: the colour texture's (default) or the output's
    ci.max_render_width = 1505, ci.max_render_height = 847, ci.output_width = 2560, ci.output_height = 1440;
    CHECK(amd::max_render(ci, def).width == 1505 && amd::max_render(ci, amd::parse_tuning("maxrender output")).width == 2560 &&
          amd::max_render(ci, amd::parse_tuning("maxrender output")).height == 1440);
    // OptiScaler's key-values (its defaults "when not set by the user", FSR31Feature_Vk.cpp:212-232), for a ratio of 1.7
    const amd::Tuning kv = amd::parse_tuning("keyvalues optiscaler");
    CHECK(kv.keyvalues && kv.changed() && !def.keyvalues);
    const auto vals = amd::optiscaler_keyvalues(2560.0f / 1505.0f);
    CHECK(vals.size() == 5 && vals[0].first == FFX_API_CONFIGURE_UPSCALE_KEY_FVELOCITYFACTOR && vals[0].second == 0.5f);
    CHECK(vals[1].second == 0.25f && std::fabs(vals[2].second - 0.5f / (2560.0f / 1505.0f)) < 1e-6f);
    CHECK(std::fabs(vals[3].second - (2560.0f / 1505.0f) / 10.0f) < 1e-6f && std::fabs(vals[4].second - (2560.0f / 1505.0f) / 20.0f) < 1e-6f);
    // the set-up line names them
    const amd::Tuning all = amd::parse_tuning("usage rw\nmaxrender output\nkeyvalues optiscaler\ndebug on");
    CHECK(amd::tuning_text(Running::amd_fsr4, all) ==
          "pre-exposure 1, no masks, planes swapped, inputs read-write, maxRenderSize the output's, OptiScaler's key-values, debug view");
}

static void amd_map() {
    // device needs: everything FFX uses when offered, float16/int8 and integer dot product; all optional
    const DeviceNeeds n = amd::device_needs();
    for (const char* e : {VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME, VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME, VK_AMD_BUFFER_MARKER_EXTENSION_NAME,
                          VK_AMD_DEVICE_COHERENT_MEMORY_EXTENSION_NAME, VK_KHR_SHADER_INTEGER_DOT_PRODUCT_EXTENSION_NAME,
                          VK_KHR_SHADER_FLOAT16_INT8_EXTENSION_NAME})
        CHECK(has_ext(n, e));
    // Not, by default, the cooperative-matrix / FP8 set of AMD's sample (29.19, SleepyPuppy, RX 9070 XT: FSR 4 drew dark
    // scenes too dark on the game's device with them; OptiScaler 0.9.5's pure-Vulkan FSR 4, from the same
    // amd_fidelityfx_upscaler_vk.dll, ran FP8 FSR 4 without darkness on a device without them, its log 981-1004)
    const char* const fsr4_native[] = {VK_KHR_COOPERATIVE_MATRIX_EXTENSION_NAME, VK_EXT_SHADER_FLOAT8_EXTENSION_NAME,
                                       VK_KHR_COMPUTE_SHADER_DERIVATIVES_EXTENSION_NAME, VK_KHR_8BIT_STORAGE_EXTENSION_NAME,
                                       VK_KHR_VULKAN_MEMORY_MODEL_EXTENSION_NAME, VK_KHR_MAINTENANCE_4_EXTENSION_NAME};
    for (const char* e : fsr4_native) CHECK(!has_ext(n, e));
    CHECK(!need_of(n, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_FEATURES_KHR) &&
          !need_of(n, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT8_FEATURES_EXT));
    // ... and with kiln/control/amd "fsr4ext on" (read when the game makes its device) the whole set as before
    const DeviceNeeds n4 = amd::device_needs(amd::Fsr4Set::native);
    for (const char* e : fsr4_native) CHECK(has_ext(n4, e));
    CHECK(need_of(n4, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_FEATURES_KHR) && n4.extensions.size() == n.extensions.size() + 6);
    CHECK(amd::parse_tuning("fsr4ext on").fsr4ext == amd::Fsr4Ext::on && amd::parse_tuning("").fsr4ext == amd::Fsr4Ext::automatic &&
          amd::parse_tuning("fsr4ext on").changed());
    for (const auto& f : n.features) CHECK(!f.required && f.bytes.size() > 16);
    const FeatureNeed* ssc = need_of(n, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SUBGROUP_SIZE_CONTROL_FEATURES);
    CHECK(ssc);
    VkPhysicalDeviceSubgroupSizeControlFeatures sscv;
    std::memcpy(&sscv, ssc->bytes.data(), sizeof sscv);
    CHECK(sscv.subgroupSizeControl && sscv.computeFullSubgroups);
    const FeatureNeed* f2 = need_of(n, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2);
    CHECK(f2);
    VkPhysicalDeviceFeatures2 f2v;
    std::memcpy(&f2v, f2->bytes.data(), sizeof f2v);
    CHECK(f2v.features.shaderStorageImageWriteWithoutFormat && f2v.features.shaderInt16 && !f2v.features.geometryShader);
    // every extension of used_if_offered is asked for
    for (const auto& u : amd::used_if_offered()) CHECK(has_ext(n, u.extension));

    // missing_used_if_offered: what FFX would misuse
    VkContext vk;
    vk.instance_api = VK_API_VERSION_1_2;
    std::vector<std::string> offered = {VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME, VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME};
    auto all = [](VkStructureType, uint32_t) { return true; };
    CHECK(amd::missing_used_if_offered(vk, offered, all) == VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);  // the game's own device
    vk.extensions = {VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME, VK_KHR_SYNCHRONIZATION_2_EXTENSION_NAME};
    CHECK(amd::missing_used_if_offered(vk, offered, all) == VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);  // extension, no feature
    vk.features.push_back({});
    {
        VkPhysicalDeviceSubgroupSizeControlFeatures s{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SUBGROUP_SIZE_CONTROL_FEATURES, nullptr, VK_TRUE, VK_TRUE};
        vk.features.back().bytes.resize(sizeof s);
        std::memcpy(vk.features.back().bytes.data(), &s, sizeof s);
        VkPhysicalDeviceSynchronization2Features y{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SYNCHRONIZATION_2_FEATURES, nullptr, VK_TRUE};
        FeatureNeed fy;
        fy.bytes.resize(sizeof y);
        std::memcpy(fy.bytes.data(), &y, sizeof y);
        vk.features.push_back(fy);
    }
    CHECK(amd::missing_used_if_offered(vk, offered, all).empty());
    // a feature the GPU does not have is not used by FFX: nothing missing
    VkContext bare;
    auto none = [](VkStructureType, uint32_t) { return false; };
    CHECK(amd::missing_used_if_offered(bare, offered, none).empty());
    // buffer marker: offering it is enough for FFX to use it
    CHECK(amd::missing_used_if_offered(bare, {VK_AMD_BUFFER_MARKER_EXTENSION_NAME}, none) == VK_AMD_BUFFER_MARKER_EXTENSION_NAME);
    // on a 1.3 instance and device the core struct counts
    VkContext core;
    core.instance_api = VK_API_VERSION_1_3;
    core.props.apiVersion = VK_API_VERSION_1_4;
    {
        VkPhysicalDeviceVulkan13Features v13{}; v13.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES;
        v13.subgroupSizeControl = VK_TRUE;
        v13.synchronization2 = VK_TRUE;
        FeatureNeed fv;
        fv.bytes.resize(sizeof v13);
        std::memcpy(fv.bytes.data(), &v13, sizeof v13);
        core.features.push_back(fv);
    }
    CHECK(amd::missing_used_if_offered(core, offered, all).empty());
    core.props.apiVersion = VK_API_VERSION_1_2;  // a 1.2 device under a 1.3 instance: the core struct does not count
    CHECK(amd::missing_used_if_offered(core, offered, all) == VK_EXT_SUBGROUP_SIZE_CONTROL_EXTENSION_NAME);

    // creation
    CreateInfo ci;  // the defaults are the game's: linear HDR colour, reverse-Z with a far plane, dynamic resolution
    // The game gives its FSR 3 no exposure texture and a pre-exposure of 0 (its port reads 1): its colour is the scene
    // before the game's own exposure, which its tone mapping applies after the upscaler. AMD FSR (FSR 4 above all: its
    // network works on the exposed signal) needs an exposure to match: AMD's own auto-exposure, as AMD recommends.
    // Without it FSR 4 took exposure 1.0 and drew a dark scene almost black (SleepyPuppy, RX 9070 XT, 29.19 beta 1).
    CHECK(amd::create_flags(ci) == (FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE | FFX_UPSCALE_ENABLE_DEPTH_INVERTED | FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION |
                                    FFX_UPSCALE_ENABLE_AUTO_EXPOSURE));
    ci.depth_infinite = true;
    CHECK(amd::create_flags(ci) & FFX_UPSCALE_ENABLE_DEPTH_INFINITE);
    ci.depth_infinite = false;
    CHECK(!(amd::create_flags(ci) & FFX_UPSCALE_ENABLE_DEPTH_INFINITE) && (amd::create_flags(ci) & FFX_UPSCALE_ENABLE_AUTO_EXPOSURE));
    CHECK(!(amd::create_flags(ci) & FFX_UPSCALE_ENABLE_NON_LINEAR_COLORSPACE));  // the colour is linear
    {
        // the test knob kiln/control/amd ("exposure one": the game's pre-exposure only, as up to 29.19 beta 1)
        amd::Tuning one = amd::parse_tuning("# A/B\nexposure one\n");
        CHECK(one.exposure == amd::Exposure::one && one.changed());
        CHECK(!(amd::create_flags(ci, one) & FFX_UPSCALE_ENABLE_AUTO_EXPOSURE));
        CHECK(amd::create_flags(ci, one) == (FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE | FFX_UPSCALE_ENABLE_DEPTH_INVERTED | FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION));
        CHECK(amd::parse_tuning("EXPOSURE = Auto\r\n").exposure == amd::Exposure::automatic && !amd::parse_tuning("").changed());
        CHECK(amd::parse_tuning("exposure maybe\nnoise").notes.size() == 2);
        // what kiln.log says at each set-up
        CHECK(amd::flags_text(amd::create_flags(ci)) == "HDR, inverted depth, dynamic resolution, auto exposure");
        CHECK(amd::flags_text(amd::create_flags(ci, one)) == "HDR, inverted depth, dynamic resolution, exposure 1 (no auto exposure)");
        CreateInfo ldr = ci;
        ldr.hdr = false;
        CHECK(amd::flags_text(amd::create_flags(ldr)) == "inverted depth, dynamic resolution, auto exposure");
    }
    CHECK(!(amd::create_flags(ci) & FFX_UPSCALE_ENABLE_MOTION_VECTORS_JITTER_CANCELLATION) &&
          !(amd::create_flags(ci) & FFX_UPSCALE_ENABLE_DISPLAY_RESOLUTION_MOTION_VECTORS));
    CHECK(amd::version_major("4.1.2") == 4 && amd::version_major("3.1.6") == 3 && amd::version_major("") == 0 && amd::version_major(nullptr) == 0);
    CHECK(amd::running_of("4.1.2") == Running::amd_fsr4 && amd::running_of("3.1.6") == Running::amd_fsr3 && amd::running_of("2.3.4") == Running::off);
    CHECK(amd::pick_fsr3({"4.1.2", "3.1.6", "2.3.4"}) == 1);
    CHECK(amd::pick_fsr3({"3.1.4", "4.1.2", "3.1.6"}) == 2);
    CHECK(amd::pick_fsr3({"3.1", "3.0.9"}) == 0);
    CHECK(amd::pick_fsr3({"4.1.2", "2.3.4"}) == -1);

    // the dispatch: the game's frame as AMD's struct
    Frame f = b0_frame();
    Texture mv = tex(VK_FORMAT_R16G16_SFLOAT, 960, 540, 0x8000);
    const ffxDispatchDescUpscale d = amd::dispatch(f, mv, true);
    CHECK(d.header.type == FFX_API_DISPATCH_DESC_TYPE_UPSCALE && d.commandList == reinterpret_cast<void*>(f.cb));
    CHECK(d.color.resource == reinterpret_cast<void*>(f.color.image) && d.color.state == FFX_API_RESOURCE_STATE_COMPUTE_READ);
    CHECK(d.color.description.format == FFX_API_SURFACE_FORMAT_R16G16B16A16_FLOAT && d.color.description.width == 960);
    CHECK(d.depth.description.format == FFX_API_SURFACE_FORMAT_R32_FLOAT && d.depth.description.usage == FFX_API_RESOURCE_USAGE_READ_ONLY);
    CHECK(d.motionVectors.resource == reinterpret_cast<void*>(mv.image) && d.motionVectors.description.format == FFX_API_SURFACE_FORMAT_R16G16_FLOAT);
    CHECK(d.reactive.resource == reinterpret_cast<void*>(f.reactive.image) && d.reactive.description.format == FFX_API_SURFACE_FORMAT_R8_UNORM);
    CHECK(d.transparencyAndComposition.resource == reinterpret_cast<void*>(f.transparency.image));
    CHECK(d.output.resource == reinterpret_cast<void*>(f.output.image) && d.output.state == FFX_API_RESOURCE_STATE_UNORDERED_ACCESS &&
          (d.output.description.usage & FFX_API_RESOURCE_USAGE_UAV) && d.output.description.width == 1920);
    CHECK(d.exposure.resource == nullptr);
    CHECK(d.jitterOffset.x == -0.25f && d.motionVectorScale.x == 960.0f && d.motionVectorScale.y == 540.0f);
    CHECK(d.renderSize.width == 960 && d.renderSize.height == 540 && d.upscaleSize.width == 1920 && d.upscaleSize.height == 1080);
    CHECK(d.reset && d.frameTimeDelta == 16.6f && d.preExposure == 0.42f && d.cameraNear == 0.01f && d.cameraFar == 10000.0f);
    CHECK(d.cameraFovAngleVertical == 1.1345f && !d.enableSharpening && d.flags == 0 && d.viewSpaceToMetersFactor == 1.0f);
    CHECK(!amd::dispatch(f, mv, false).reset);
    f.reset = true;
    CHECK(amd::dispatch(f, mv, false).reset);
    f.depth.format = VK_FORMAT_D32_SFLOAT;  // the first frame's depth buffer: a depth target for AMD
    CHECK(amd::dispatch(f, mv, false).depth.description.usage & FFX_API_RESOURCE_USAGE_DEPTHTARGET);
    f.sharpness = 0.5f;
    CHECK(amd::dispatch(f, mv, false).enableSharpening && amd::dispatch(f, mv, false).sharpness == 0.5f);
    CHECK(std::string(amd::code_name(FFX_API_RETURN_ERROR_PARAMETER)).find("parameter") != std::string::npos);
    // AMD's API cannot describe the game's R16G16_SNORM motion vectors: why Kiln converts them (upscale_mv.h)
    CHECK(ffxApiGetSurfaceFormatVK(VK_FORMAT_R16G16_SNORM) == FFX_API_SURFACE_FORMAT_UNKNOWN);
}

// FSR 4's sets on the game's device (0.2.0-dev.31.13): what AMD's selection takes on a GPU decides it, as the 2.4.0 DLL's
// providers do (ffxProvider_FSR4::IsSupported for FP8; the INT8 models otherwise). On an RX 6900 XT (31.11, kiln-win1)
// FSR 4 4.1.2's INT8 model drew a black screen on a device without compute-shader derivatives, which FSR 4's auto exposure
// and the RDNA 3 / lite INT8 prepass declare; the RX 9070 XT's FP8 device stays without AMD's sample's set (29.21).
static void amd_fsr4_sets() {
    amd::GpuFacts rx6900;  // RDNA 2: no cooperative matrix, derivatives offered
    rx6900.vendor = amd::kVendorAmd;
    rx6900.type = VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU;
    rx6900.derivatives_ext = rx6900.derivative_linear = true;
    amd::GpuFacts rx7900 = rx6900;  // RDNA 3: cooperative matrix, no FP8
    rx7900.coop_matrix_ext = rx7900.coop_matrix = true;
    amd::GpuFacts rx9070 = rx7900;  // RDNA 4: cooperative matrix + FP8
    rx9070.float8_ext = true;
    amd::GpuFacts apu = rx9070;     // an integrated AMD GPU with both: AMD's FP8 test leaves it to the INT8 models
    apu.type = VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU;
    amd::GpuFacts nv = rx9070;
    nv.vendor = 0x10de;
    CHECK(!amd::amd_fp8_gpu(rx6900) && !amd::amd_fp8_gpu(rx7900) && amd::amd_fp8_gpu(rx9070) && !amd::amd_fp8_gpu(apu) && !amd::amd_fp8_gpu(nv));
    amd::GpuFacts no_coop_feature = rx9070;  // offers both extensions but has no cooperativeMatrix: not FP8 for AMD
    no_coop_feature.coop_matrix = false;
    CHECK(!amd::amd_fp8_gpu(no_coop_feature));
    using S = amd::Fsr4Set;
    using E = amd::Fsr4Ext;
    CHECK(amd::choose_fsr4_set(rx6900, E::automatic).set == S::int8 && amd::choose_fsr4_set(rx7900, E::automatic).set == S::int8);
    CHECK(amd::choose_fsr4_set(apu, E::automatic).set == S::int8 && amd::choose_fsr4_set(no_coop_feature, E::automatic).set == S::int8);
    CHECK(amd::choose_fsr4_set(rx9070, E::automatic).set == S::none);  // the 9070 XT stays as 29.21 to 31.12
    CHECK(amd::choose_fsr4_set(nv, E::automatic).set == S::none);
    CHECK(amd::choose_fsr4_set(rx6900, E::off).set == S::none && amd::choose_fsr4_set(rx9070, E::on).set == S::native &&
          amd::choose_fsr4_set(nv, E::on).set == S::native);
    // the kiln.log reasons say which and why
    const amd::Fsr4SetChoice c6 = amd::choose_fsr4_set(rx6900, E::automatic);
    CHECK(c6.why.find("INT8") != std::string::npos && c6.why.find("compute-shader derivatives") != std::string::npos &&
          c6.why.find("cannot be added") == std::string::npos);
    amd::GpuFacts old_driver = rx6900;
    old_driver.derivatives_ext = false;
    CHECK(amd::choose_fsr4_set(old_driver, E::automatic).set == S::int8 &&
          amd::choose_fsr4_set(old_driver, E::automatic).why.find("does not offer VK_KHR_compute_shader_derivatives") != std::string::npos);
    CHECK(amd::choose_fsr4_set(rx9070, E::automatic).why.find("FP8") != std::string::npos);
    CHECK(amd::choose_fsr4_set(nv, E::automatic).why.find("not an AMD GPU") != std::string::npos);
    CHECK(amd::choose_fsr4_set(rx6900, E::off).why.find("fsr4ext off") != std::string::npos);
    // the INT8 set: compute-shader derivatives (linear groups, what the SPIR-V declares), nothing else of the six
    const DeviceNeeds base = amd::device_needs(S::none), int8 = amd::device_needs(S::int8);
    CHECK(int8.extensions.size() == base.extensions.size() + 1 && has_ext(int8, VK_KHR_COMPUTE_SHADER_DERIVATIVES_EXTENSION_NAME));
    for (const char* e : {VK_KHR_COOPERATIVE_MATRIX_EXTENSION_NAME, VK_EXT_SHADER_FLOAT8_EXTENSION_NAME, VK_KHR_8BIT_STORAGE_EXTENSION_NAME,
                          VK_KHR_VULKAN_MEMORY_MODEL_EXTENSION_NAME, VK_KHR_MAINTENANCE_4_EXTENSION_NAME})
        CHECK(!has_ext(int8, e) && !has_ext(base, e));
    CHECK(!has_ext(base, VK_KHR_COMPUTE_SHADER_DERIVATIVES_EXTENSION_NAME));
    const FeatureNeed* dv = need_of(int8, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COMPUTE_SHADER_DERIVATIVES_FEATURES_KHR);
    CHECK(dv && !dv->required && !need_of(base, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COMPUTE_SHADER_DERIVATIVES_FEATURES_KHR));
    VkPhysicalDeviceComputeShaderDerivativesFeaturesKHR dvv;
    std::memcpy(&dvv, dv->bytes.data(), sizeof dvv);
    CHECK(dvv.computeDerivativeGroupLinear == VK_TRUE && dvv.computeDerivativeGroupQuads == VK_FALSE);
    CHECK(!need_of(int8, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_MATRIX_FEATURES_KHR) &&
          !need_of(int8, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_8BIT_STORAGE_FEATURES) &&
          !need_of(int8, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_MEMORY_MODEL_FEATURES));
    // the knobs: fsr4ext auto|off|on, check auto|off (anything else is not understood, and says so)
    CHECK(amd::parse_tuning("fsr4ext auto").fsr4ext == E::automatic && !amd::parse_tuning("fsr4ext auto").changed());
    CHECK(amd::parse_tuning("fsr4ext off").fsr4ext == E::off && amd::parse_tuning("fsr4ext off").changed());
    CHECK(amd::parse_tuning("FSR4EXT=On").fsr4ext == E::on && amd::parse_tuning("fsr4ext int8").notes.size() == 1);
    CHECK(amd::parse_tuning("check off").check_off && amd::parse_tuning("check off").changed() && !amd::parse_tuning("check auto").check_off &&
          !amd::parse_tuning("").check_off && amd::parse_tuning("check maybe").notes.size() == 1);
    CHECK(amd::tuning_text(Running::amd_fsr4, amd::parse_tuning("check off")) == "pre-exposure 1, no masks, planes swapped, no output check");
    // the set-up line's device words
    CHECK(amd::fsr4_device_text(S::int8, true) == "INT8 device: compute-shader derivatives on");
    CHECK(amd::fsr4_device_text(S::int8, false).find("not on") != std::string::npos);
    CHECK(amd::fsr4_device_text(S::none, false) == "device without FSR 4's sets" && amd::fsr4_device_text(S::native, true).find("fsr4ext on") != std::string::npos);
}

// The output check (upscale_probe_logic.h): the slots the probe shader writes, the verdict, when it runs and is read.
static probe::Slot slot(uint32_t tag, float c_max, float c_sum, float o_max, float o_sum, uint32_t c_bad = 0, uint32_t o_bad = 0) {
    probe::Slot s{};
    s.tag = tag;
    s.points = 4;
    s.colour_bad = c_bad, s.output_bad = o_bad;
    s.colour_max = c_max, s.colour_sum = c_sum, s.output_max = o_max, s.output_sum = o_sum;
    return s;
}
static probe::Result fill(const probe::Slot& one, uint32_t tag = 7) {
    std::vector<probe::Slot> s(probe::kThreads, one);
    probe::Result r;
    CHECK(probe::reduce(s.data(), probe::kThreads, tag, &r));
    return r;
}
static void output_check() {
    CHECK(probe::kBufferBytes == 8192 && probe::kPoints == 1024);
    // a whole result needs every slot's tag (the GPU wrote all of them)
    std::vector<probe::Slot> s(probe::kThreads, slot(7, 0.4f, 1.0f, 0.5f, 1.2f));
    probe::Result r;
    CHECK(probe::reduce(s.data(), probe::kThreads, 7, &r));
    CHECK(r.colour.points == 1024 && r.output.points == 1024 && r.colour.nonfinite == 0);
    CHECK(std::fabs(r.colour.mean_lum - 0.25) < 1e-6 && std::fabs(r.output.mean_lum - 0.3) < 1e-6 && std::fabs(r.output.max_lum - 0.5) < 1e-6);
    s[200].tag = 6;  // one slot still from before
    CHECK(!probe::reduce(s.data(), probe::kThreads, 7, &r));
    CHECK(!probe::reduce(s.data(), probe::kThreads, 0, &r) && !probe::reduce(nullptr, 0, 7, &r));
    // a picture, about as bright as the game's colour: fine
    CHECK(probe::judge(fill(slot(7, 0.4f, 1.0f, 0.5f, 1.2f))) == probe::Verdict::ok);
    // FSR 4 too dark (the RX 9070 XT's dark scenes) is still a picture: not this check's business
    CHECK(probe::judge(fill(slot(7, 0.4f, 1.0f, 0.04f, 0.1f))) == probe::Verdict::ok);
    // black: the RX 6900 XT's FSR 4 (31.11)
    CHECK(probe::judge(fill(slot(7, 0.4f, 1.0f, 0.0f, 0.0f))) == probe::Verdict::black);
    CHECK(probe::judge(fill(slot(7, 0.4f, 1.0f, 0.004f, 0.01f))) == probe::Verdict::black);
    // NaN: a quarter of the points or more
    CHECK(probe::judge(fill(slot(7, 0.4f, 1.0f, 0.0f, 0.0f, 0, 4))) == probe::Verdict::nan);
    CHECK(probe::judge(fill(slot(7, 0.4f, 1.0f, 0.5f, 0.9f, 0, 1))) == probe::Verdict::nan);  // 1 of 4: 25%
    {
        std::vector<probe::Slot> few(probe::kThreads, slot(7, 0.4f, 1.0f, 0.5f, 1.2f));
        for (int i = 0; i < 10; ++i) few[i].output_bad = 1, few[i].output_sum = 0.9f;  // 10 of 1024: a few stray NaN pixels
        CHECK(probe::reduce(few.data(), probe::kThreads, 7, &r) && probe::judge(r) == probe::Verdict::ok);
    }
    // the game's own picture black (a load, a fade) or not finite: no verdict, the check looks again
    CHECK(probe::judge(fill(slot(7, 0.0f, 0.0f, 0.0f, 0.0f))) == probe::Verdict::scene_black);
    CHECK(probe::judge(fill(slot(7, 5e-6f, 1e-5f, 0.0f, 0.0f))) == probe::Verdict::scene_black);
    CHECK(probe::judge(fill(slot(7, 0.0f, 0.0f, 0.0f, 0.0f, 4, 4))) == probe::Verdict::input_bad);
    CHECK(probe::bad(probe::Verdict::black) && probe::bad(probe::Verdict::nan) && !probe::bad(probe::Verdict::scene_black) &&
          !probe::bad(probe::Verdict::ok));
    const std::string t = probe::readout_text(fill(slot(7, 0.4f, 1.0f, 0.0f, 0.0f)));
    CHECK(t.find("output: mean luminance 0") != std::string::npos && t.find("0 of 1024 points not finite") != std::string::npos &&
          t.find("the game's colour: mean 0.25") != std::string::npos);
    CHECK(std::string(probe::verdict_text(probe::Verdict::nan)).find("NaN") != std::string::npos);
    CHECK(fsr4_black_text("the picture is black") == "its picture came out wrong on this graphics card (the picture is black): FSR 3.1 runs until the game restarts");

    // when: kWarmFrames after a set-up, read kReadFrames later, once
    probe::Schedule c;
    CHECK(!c.due_record(100) && !c.active());
    c.arm(100);
    CHECK(c.active() && !c.due_record(129) && c.due_record(130));
    c.recorded(130, 9);
    CHECK(!c.due_record(131) && !c.due_read(137) && c.due_read(138) && c.tag == 9 && !c.overdue(369) && c.overdue(370));
    c.stop();
    CHECK(!c.due_read(500) && !c.due_record(500) && !c.active());  // done: nothing per frame after the check
    // the game's picture black: again a second later, up to kMaxTries
    c.arm(0);
    for (uint32_t i = 0; i < probe::kMaxTries; ++i) {
        const uint64_t at = c.next;
        CHECK(c.due_record(at));
        c.recorded(at, i + 1);
        if (i + 1 < probe::kMaxTries) {
            CHECK(c.retry(at + probe::kReadFrames) && c.next == at + probe::kReadFrames + probe::kRetryFrames);
        } else {
            CHECK(!c.retry(at + probe::kReadFrames) && !c.active());
        }
    }
    // a new set-up starts it again
    c.arm(1000);
    CHECK(c.due_record(1030) && c.tries == 0);
    // the readback waits past the frames the GPU may still run (upscale_logic.h kRetireFrames)
    CHECK(probe::kReadFrames > kRetireFrames);
}

int main(int argc, char** argv) {
    const std::string tmp = argc > 1 ? argv[1] : "/tmp";
    settings();
    aside(tmp);
    aside_game_xess(tmp);
    description();
    command();
    frame_values();
    frames();
    calls();
    status();
    restart_lead();
    latch();
    amd_map();
    amd_fsr4_model();
    amd_optiscaler_knobs();
    amd_fsr4_inputs();
    amd_fsr4_sets();
    output_check();
    exposure_range();
    std::printf("upscale_test: %d checks passed\n", g_checks);
    return 0;
}
