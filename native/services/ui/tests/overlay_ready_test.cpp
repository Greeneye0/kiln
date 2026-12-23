// SPDX-License-Identifier: MIT
// The overlay store's start (overlay_store.cpp's ready()) over a fake KilnApi with a client build's own values: it comes
// on when all of it is there, and whatever is missing is the reason the capability row and the log give. Linux host only:
// no game, GPU or Wine (stubs/windows.h maps __try to try).
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../overlay_store.cpp"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

// what the other files of kiln-ui answer
static bool link_in = true;
namespace kui {
const KilnApi* g_api = nullptr;  // ui.cpp's
KilnOwner g_owner = 0;
bool preview_frame_link(char (&why)[160]) {
    std::snprintf(why, sizeof why, "%s", link_in ? "" : "preview/RecordFrame did not resolve");
    return link_in;
}
bool image_decode_png(const void*, size_t, std::vector<uint8_t>*, uint32_t*, uint32_t*) { return false; }
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames*) { return KILN_ERR_UNAVAILABLE; }
}  // namespace gpu_frames
}  // namespace kui

namespace {
// client 27410447's values (sigdb/builds/client); overlay_sigdb_test.py checks them on the exes
const std::map<std::string, int64_t> kMeasured = {
    {"preview/app.target_renderer", 0x5a0}, {"render/renderer.graph_owner", 0xe50}, {"preview/owner.device", 8},
    {"render/device.upload_heap", 0x5d8},   {"render/heap.limit", 0x10},            {"preview/target.desc_flags", 0x1010001},
    {"ui/image.usage_sampled", 6},          {"preview/image_desc.mips", 0x12},      {"preview/image_desc.bytes", 0x30},
    {"ui/upload.result_bytes", 0x40},       {"preview/target.desc", 0xc8},          {"preview/target.width", 0xcc},
    {"preview/target.height", 0xd0},        {"preview/target.depth", 0xd4},         {"preview/target.flags_at", 0xd8},
    {"preview/target.kind", 0xdc},          {"preview/target.format", 0xdd},        {"preview/target.usage_at", 0xde},
    {"preview/target.zero_q0", 0xe0},       {"preview/target.zero_q1", 0xe8},       {"preview/target.zero_d", 0xf0},
    {"preview/target.zero_b0", 0xf4},       {"preview/target.zero_b1", 0xf6}};

std::map<std::string, int64_t> constants;
std::map<std::string, bool> features;
uint32_t side = KILN_SIDE_CLIENT, unresolved = 0;  // the game function that did not resolve (its stable id)
struct Line {
    int level;
    std::string text;
};
std::vector<Line> lines;

KilnGateFunctionsApi functions() {
    KilnGateFunctionsApi t{};
    t.header = {sizeof t, KILN_GATE_FUNCTIONS_VERSION};
    t.state = [](uint32_t id) -> uint32_t { return id == unresolved ? KILN_GF_STATE_UNRESOLVED : KILN_GF_STATE_RESOLVED; };
    return t;
}
const KilnGateFunctionsApi kFunctions = functions();

KilnApi host() {
    KilnApi a{};
    a.size = sizeof a;
    a.side = []() -> uint32_t { return side; };
    a.feature = [](KilnStr n) -> bool {
        const auto it = features.find(std::string(n.ptr, n.len));
        return it != features.end() && it->second;
    };
    a.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        const auto it = constants.find(std::string(n.ptr, n.len));
        if (it == constants.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    a.service = [](KilnStr n, uint32_t) -> const void* {
        return std::string(n.ptr, n.len) == KILN_GATE_FUNCTIONS_SERVICE ? &kFunctions : nullptr;
    };
    a.log = [](KilnOwner, int32_t level, KilnStr t) { lines.push_back({level, std::string(t.ptr, t.len)}); };
    return a;
}
const KilnApi kApi = host();

void reset() {
    constants = kMeasured;
    features = {{"ui.model_overlay", true}, {"render.gpu_frames", true}};
    side = KILN_SIDE_CLIENT;
    unresolved = 0;
    link_in = true;
    kui::overlay_store::ui_frame_linked(true);
    lines.clear();
}

// A start with what the case took away: off, and the row's text and one log line say `why`.
void off(const char* why, int level = KILN_LOG_WARN) {
    kui::overlay_store::ready(&kApi, 7);
    const auto s = kui::overlay_store::core().status();
    CHECK(!s.available);
    CHECK(std::strstr(s.why, why) != nullptr);
    CHECK(lines.size() == 1 && lines[0].level == level && lines[0].text.find(why) != std::string::npos);
    if (failures) std::printf("  \"%s\": row \"%s\", log \"%s\"\n", why, s.why, lines.empty() ? "" : lines[0].text.c_str());
    reset();
}
}  // namespace

int main() {
    // as kiln_plugin_main leaves it: the shared api, owner and function bindings are there before any ready()
    kui::g_api = &kApi;
    kui::g_owner = 7;
    CHECK(kiln::gate::functions::bind_from(&kApi) == &kFunctions);
    // before the start the row says so: seen in a game, it means ready() never ran to its end
    auto s = kui::overlay_store::core().status();
    CHECK(!s.available && std::strcmp(s.why, "the overlay's GPU side has not started") == 0);

    reset();
    kui::overlay_store::ready(&kApi, 7);
    s = kui::overlay_store::core().status();
    CHECK(s.available && s.why[0] == 0 && lines.empty());
    if (!s.available) std::printf("  off with everything there: %s\n", s.why);

    features["ui.model_overlay"] = false;
    off("ui.model_overlay is off on this game build");
    features["render.gpu_frames"] = false;
    off("render.gpu_frames");
    for (const auto& [name, value] : kMeasured) {
        constants.erase(name);
        off(name == "ui/upload.result_bytes" ? "ui/upload.result_bytes" : (name + " did not resolve").c_str());
    }
    namespace gf = kiln::gate::functions;
    const struct {
        uint32_t id;
        const char* symbol;
    } called[] = {{gf::preview::imageAllocate::kStableId, gf::preview::imageAllocate::kSymbol},
                  {gf::preview::imageRelease::kStableId, gf::preview::imageRelease::kSymbol},
                  {gf::ui::imageUpload::kStableId, gf::ui::imageUpload::kSymbol},
                  {gf::ui::bindImage::kStableId, gf::ui::bindImage::kSymbol},
                  {gf::render::allocateBindlessRange::kStableId, gf::render::allocateBindlessRange::kSymbol}};
    for (const auto& f : called) {
        unresolved = f.id;
        off(f.symbol);
    }
    constants["preview/image_desc.bytes"] = 0x38;
    off("the image description does not fit");
    constants["ui/upload.result_bytes"] = 0x88;
    off("larger than Kiln's room");
    constants["preview/target.width"] = 0x400;
    off("layout does not fit");
    kui::overlay_store::ui_frame_linked(false);
    off("the game's UI frame is not hooked");
    link_in = false;
    off("preview/RecordFrame did not resolve");
    side = KILN_SIDE_SERVER;
    off("the game client's", KILN_LOG_DEBUG);

    kui::overlay_store::ready(&kApi, 7);  // a later start with everything there comes on again
    CHECK(kui::overlay_store::core().status().available);

    std::printf("overlay_ready: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
