// SPDX-License-Identifier: MIT
// See ui_map_emf_adapter.h. Compiled with the include paths of kiln-emf's own host tests.
#include "ui_map_emf_adapter.h"

#include <algorithm>
#include <cstdio>

#include "canvas_host.h"
#include "canvas_service.h"

namespace kemf {
const KilnApi* g_api;
KilnOwner g_owner = emfadapter::kOwner;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
static uint64_t g_now = 1000;
uint64_t now_ms() { return g_now; }
void logf(int, const char* fmt, ...) {
    char line[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(line, sizeof line, fmt, ap);
    va_end(ap);
    emfadapter::log().push_back(line);
}
void refuse(const Mod*, const char*, const char*, bool) {}
}  // namespace kemf

namespace emfadapter {
namespace {
const KilnMapApi* g_map = nullptr;
const void* KILN_CALL service(KilnStr name, uint32_t) { return kemf::sv(name) == KILN_MAP_SERVICE ? g_map : nullptr; }
kemf::Mod* mod_of(int n) {
    static kemf::Mod mods[4];
    mods[n].id = "mod" + std::to_string(n);
    mods[n].owner = emfadapter::kModOwner + static_cast<uint64_t>(n);
    return &mods[n];
}
uint32_t serial_of(const char* id) {
    const auto view = kemf::canvas_store().view();
    for (const auto& c : *view)
        if (c.id == id) return c.serial;
    return 0;
}
}  // namespace

void start(const KilnMapApi* map) {
    static KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    kemf::g_api = &api;
    g_map = map;
    kemf::canvas_shutdown();
    log().clear();
    kemf::CanvasSources sources;
    sources.image = +[](uint32_t icon, KilnHandle* out) { return (*out = icon) != 0; };
    kemf::canvas_init(sources);
}
void use(const KilnMapApi* map) { g_map = map; }
void stop() { kemf::canvas_shutdown(); }

bool set(int mod, const char* id, const EmfCanvas* c) { return kemf::canvas_api_set(mod_of(mod), id, c); }
bool draw(int mod, const char* id, const EmfCanvasCmd* cmds, uint32_t count) {
    return kemf::canvas_api_draw(mod_of(mod), id, cmds, count);
}

void step(uint64_t ms) {
    kemf::g_now += ms;
    kemf::canvas_client_step();
}
void world_stops() { kemf::canvas_world_stopping(KILN_WORLD_CLIENT); }

std::vector<Item> items(const char* id) {
    std::vector<KilnEmfCanvasHead> heads(32);
    std::vector<KilnEmfCanvasItem> rows(4096);
    std::string text(65536, '\0');
    KilnEmfCanvasSnapshot s{};
    s.size = sizeof s;
    s.heads = heads.data(), s.head_capacity = static_cast<uint32_t>(heads.size());
    s.items = rows.data(), s.item_capacity = static_cast<uint32_t>(rows.size());
    s.text = text.data(), s.text_capacity = static_cast<uint32_t>(text.size());
    std::vector<Item> out;
    if (kemf::canvas_service()->snapshot(&s) != KILN_OK) return out;
    const uint32_t serial = serial_of(id);
    for (uint32_t h = 0; h < s.head_count; ++h) {
        if (heads[h].canvas != serial) continue;
        for (uint32_t n = 0; n < heads[h].item_count; ++n) {
            const KilnEmfCanvasItem& r = rows[heads[h].first_item + n];
            Item i;
            i.kind = r.kind;
            i.image = r.image;
            std::copy_n(r.a, 9, i.a);
            i.text = text.substr(r.text_offset, r.text_length);
            out.push_back(std::move(i));
        }
    }
    return out;
}
bool map_ready(const char* id) { return kemf::canvas_service()->map_ready(serial_of(id)) != 0; }
size_t canvases() { return kemf::canvas_store().view()->size(); }
std::vector<std::string>& log() {
    static std::vector<std::string> lines;
    return lines;
}
}  // namespace emfadapter
