// SPDX-License-Identifier: MIT
// kiln.vfx's surface module for kiln.ui (kiln_vfx_surface_internal.h, kiln.internal.vfx.surface; docs/kiln/modding/materials.md).
//
// The boot build links every transparent material whose hook passed into one surface module (cook/spvlink.cpp link_surface_module) and
// publishes it here. kiln.ui, when the game creates a fragment shader that may be the Grid pass's, asks for the graft
// (cook/spvlink.cpp graft_grid_surface): the game's shader with kiln_surface_dispatch in it, which draws a Kiln record with its hook and every
// other record exactly as before. kiln.ui hands the driver that shader and reports how it went; the row vfx.surface_transparent says it:
//  - pending (session) until the game made the pipeline: no module yet, no transparent material this start, or the grafted
//    shader went to the driver and its pipeline isn't made yet;
//  - available once a pipeline with the grafted shader was made: the hooks run in the game's Grid pass;
//  - unavailable when kiln.ui leaves the game's shader as it is (switched off, refused by the graft or the driver), with kiln.ui's reason.
// Wherever the hooks don't run, the transparent materials draw the game's grid in their tints (the owner's fallback, 2026-12-20).
#include "surface.h"

#include <algorithm>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>

#include "cook/vfxcook.h"
#include "core.h"
#include "services/kiln_caps.h"
#include "services/kiln_ui.h"

namespace kvx::surface {
namespace {

constexpr char kRow[] = "vfx.surface_transparent";

const KilnApi* g_api = nullptr;
KilnOwner g_self = 0;
std::mutex g_mu;
std::shared_ptr<const std::vector<uint8_t>> g_module;  // this start's surface module, or null
uint32_t g_cases = 0, g_hooks = 0;
bool g_published = false;                             // the boot build ran (and published, possibly nothing)
uint32_t g_off_reason = KILN_CAP_REASON_NONE;          // the boot build's: no hook can run this start (publish's off_reason)
std::string g_off_why;
bool g_unregistered = false;                           // kiln-core refused the table (unpublished)
uint32_t g_ui = 0;                                     // kiln.ui's last report (KILN_VFX_SURFACE_*), 0: none yet
uint32_t g_ui_reason = KILN_CAP_REASON_NONE;
std::string g_ui_why;

struct Row {
    uint32_t state = KILN_CAP_PENDING, reason = KILN_CAP_REASON_SESSION;
    std::string text;
};

// The row from the state; under g_mu.
Row row_locked() {
    Row r;
    if (g_unregistered) {
        r.state = KILN_CAP_UNAVAILABLE;
        r.reason = KILN_CAP_REASON_FAULTED;
        r.text = "kiln.internal.vfx.surface could not be registered: transparent materials draw the game's grid in their tints";
        return r;
    }
    if (g_published && g_off_reason != KILN_CAP_REASON_NONE) {
        r.state = KILN_CAP_UNAVAILABLE;
        r.reason = g_off_reason;
        r.text = g_off_why;
        return r;
    }
    if (g_ui == KILN_VFX_SURFACE_OFF) {
        r.state = KILN_CAP_UNAVAILABLE;
        r.reason = g_ui_reason;
        r.text = g_ui_why + ": transparent materials draw the game's grid in their tints";
        return r;
    }
    if (g_module && g_ui == KILN_VFX_SURFACE_RUNS) {
        r.state = KILN_CAP_AVAILABLE;
        r.reason = KILN_CAP_REASON_NONE;
        r.text = "kiln.ui runs " + std::to_string(g_cases) + " transparent material(s) with " + std::to_string(g_hooks) +
                 " hook(s) in the game's Grid pass";
        return r;
    }
    if (!g_published) r.text = "kiln.vfx builds the transparent materials' hooks when the mods load";
    else if (!g_module) r.text = "no transparent material was built this start";
    else if (g_ui == KILN_VFX_SURFACE_GRAFTED) r.text = "the game's Grid shader has the hooks; its pipeline isn't made yet";
    else r.text = "the hooks are built; kiln.ui grafts them when the game creates its Grid shader";
    return r;
}

void report(const Row& r) {
    if (!g_api || !g_self) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    caps->report(g_self, KilnStr{kRow, sizeof(kRow) - 1}, r.state, r.reason, KilnStr{r.text.data(), r.text.size()});
}

void refresh() {
    // kiln.caps can call subscribers, so report unlocked. Serialize snapshots so an in-flight success
    // cannot overwrite a newer refusal from a second driver thread or a subscriber.
    static bool reporting = false, again = false;
    std::unique_lock lk(g_mu);
    if (reporting) {
        again = true;
        return;
    }
    do {
        again = false;
        const Row r = row_locked();
        reporting = true;
        lk.unlock();
        report(r);
        lk.lock();
        reporting = false;
    } while (again);
}

void copy_text(const std::string& s, char* out, size_t cap) {
    if (!out || !cap) return;
    const size_t n = std::min(s.size(), cap - 1);
    std::memcpy(out, s.data(), n);
    out[n] = 0;
}

KilnResult KILN_CALL t_status(KilnVfxSurfaceStatus* out) {
    if (!out || out->size < sizeof(KilnVfxSurfaceStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    out->cases = g_module ? g_cases : 0;
    out->hooks = g_module ? g_hooks : 0;
    out->reserved = 0;
    out->bytes = g_module ? g_module->size() : 0;
    return KILN_OK;
}

KilnResult KILN_CALL t_graft(const uint32_t* fs, size_t fs_words, uint32_t* out, size_t cap_words, size_t* out_words, char* why, size_t why_cap) {
    if (!fs || !out_words) {
        copy_text("no shader", why, why_cap);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    *out_words = 0;
    try {
        std::shared_ptr<const std::vector<uint8_t>> module;
        {
            std::lock_guard lk(g_mu);
            module = g_module;
        }
        std::vector<uint32_t> grafted;
        const kvb::GridGraftInfo g =
            kvb::graft_grid_surface(fs, fs_words, module ? module->data() : nullptr, module ? module->size() : 0, &grafted);
        copy_text(g.why, why, why_cap);
        if (g.verdict == kvb::GridGraft::not_grid) return KILN_ERR_NOT_FOUND;
        if (!module) {
            copy_text("no transparent material of a mod has a shader that passed its checks this start", why, why_cap);
            return KILN_ERR_UNAVAILABLE;
        }
        if (g.verdict == kvb::GridGraft::refused) return KILN_ERR_INVALID_ARGUMENT;
        *out_words = grafted.size();
        if (!out || cap_words < grafted.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(out, grafted.data(), grafted.size() * 4);
        return KILN_OK;
    } catch (const std::exception& e) {
        copy_text(std::string("the graft failed (") + e.what() + ")", why, why_cap);
        return KILN_ERR_INTERNAL;
    } catch (...) {
        copy_text("the graft failed", why, why_cap);
        return KILN_ERR_INTERNAL;
    }
}

void KILN_CALL t_report(uint32_t state, uint32_t reason, const char* why) {
    if (state < KILN_VFX_SURFACE_GRAFTED || state > KILN_VFX_SURFACE_OFF) return;
    try {
        std::string said;
        {
            std::lock_guard lk(g_mu);
            // OFF stays for the session with its first why: some Grid draw (a refused variant, a switch) shows the tinted grid even
            // if another variant runs the hooks
            if (g_ui == KILN_VFX_SURFACE_OFF) return;
            if (state != KILN_VFX_SURFACE_OFF && !g_module) return;  // a late pipeline after rollback
            if (state == KILN_VFX_SURFACE_GRAFTED && g_ui == KILN_VFX_SURFACE_RUNS) return;  // another copy of a shader that already runs
            if (state == g_ui) return;                                                        // nothing new
            g_ui = state;
            // switched off (policy) or anything else that left the game's shader as it is (faulted); not-applicable is only a game
            // build's per-build evidence (kiln_caps.h), never kiln.ui's to give
            g_ui_reason = state == KILN_VFX_SURFACE_OFF && reason == KILN_CAP_REASON_POLICY ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_FAULTED;
            g_ui_why = why && *why ? std::string(why, strnlen(why, 400)) : std::string("kiln.ui left the game's Grid shader as it is");
            said = g_ui_why;
        }
        if (state == KILN_VFX_SURFACE_OFF) KV_W("vfx: %s: transparent materials draw the game's grid in their tints", said.c_str());
        else if (state == KILN_VFX_SURFACE_RUNS) KV_I("vfx: kiln.ui runs the transparent materials' hooks in the game's Grid pass");
        refresh();
    } catch (...) {
    }
}

const KilnVfxSurfaceInternalApi kTable = {
    {sizeof(KilnVfxSurfaceInternalApi), KILN_VFX_SURFACE_INTERNAL_VERSION},
    &t_status,
    &t_graft,
    &t_report,
};

}  // namespace

void start(const KilnApi* api, KilnOwner self) {
    g_api = api;
    g_self = self;
    refresh();
}

void publish(const std::vector<uint8_t>& module, uint32_t cases, uint32_t hooks, uint32_t off_reason, const std::string& off_why) {
    try {
        // All services have registered by the boot build. A disabled or absent kiln.ui gets no on_ready or presents.
        const bool missing = off_reason == KILN_CAP_REASON_NONE && g_api &&
                             !g_api->service(KilnStr{KILN_UI_SERVICE, sizeof(KILN_UI_SERVICE) - 1}, 1);
        constexpr char no_ui[] = "kiln.ui is missing or disabled: transparent materials draw the game's grid in their tints";
        if (missing && !module.empty()) KV_W("vfx: %s", no_ui);
        const bool off = missing || off_reason != KILN_CAP_REASON_NONE;
        auto made = module.empty() || off ? nullptr : std::make_shared<const std::vector<uint8_t>>(module);
        {
            std::lock_guard lk(g_mu);
            g_module = std::move(made);
            g_cases = g_module ? cases : 0;
            g_hooks = g_module ? hooks : 0;
            g_off_reason = off_reason;
            g_off_why = off_why;
            if (missing) {
                g_off_reason = KILN_CAP_REASON_SERVICE_MISSING;
                g_off_why = no_ui;
            } else if (off && g_off_why.empty())
                g_off_why = "transparent materials' hooks are off this start";
            g_published = true;
        }
        refresh();
    } catch (...) {  // out of memory copying the module: no hook this start, the tinted grids draw
        {
            std::lock_guard lk(g_mu);
            g_module = nullptr;
            g_cases = g_hooks = 0;
            g_off_reason = KILN_CAP_REASON_FAULTED;
            g_off_why = "kiln.vfx could not keep the surface module: transparent materials draw the game's grid in their tints";
            g_published = true;
        }
        refresh();
    }
}

void publish_build(const kvb::CookResult& r, const kvb::CookOptions& opt) {
    if (opt.skip_materials)
        publish({}, 0, 0, KILN_CAP_REASON_FAULTED,
                "this game build changed what Kiln's materials are written for: transparent materials are off until Kiln is updated");
    else if (!opt.skip_surfaces.empty())
        publish({}, 0, 0, KILN_CAP_REASON_FAULTED, "transparent materials are off: " + opt.skip_surfaces);
    else if (opt.skip_shaders)
        publish({}, 0, 0, KILN_CAP_REASON_POLICY,
                "mods' own shaders are off (kiln/config/vfx.json \"shaders\": false): transparent materials draw the game's grid in their tints");
    else if (!r.surface_module.empty())
        publish(r.surface_module, r.surface.cases, r.surface.hooks);
    else {
        // Only served Grid records matter. The cook already warned about each missing hook or the failed link.
        bool skipped = false;
        for (const auto& m : r.materials) {
            if (m.effect != kvb::kEffectGrid) continue;
            if (!opt.skip_shader_mods.count(m.mod))
                return publish({}, 0, 0, KILN_CAP_REASON_FAULTED,
                               "no enabled surface hook passed its checks and linked: transparent materials draw the game's grid in their tints");
            skipped = true;
        }
        if (skipped)
            publish({}, 0, 0, KILN_CAP_REASON_POLICY,
                    "skipShaderMods covers every transparent material: they draw the game's grid in their tints");
        else
            publish({}, 0, 0);
    }
}

// Called by build_forget under boot.cpp's lock: the row is not reported from here (kiln.caps may call its subscribers); the next publish does.
void forget() {
    std::lock_guard lk(g_mu);
    g_module = nullptr;
    g_cases = g_hooks = 0;
    g_off_reason = KILN_CAP_REASON_NONE;
    g_off_why.clear();
    g_published = false;
    if (g_ui != KILN_VFX_SURFACE_OFF) g_ui = 0;
}

void unpublished() {
    {
        std::lock_guard lk(g_mu);
        g_unregistered = true;
    }
    refresh();
}

const KilnVfxSurfaceInternalApi* table() { return &kTable; }

}  // namespace kvx::surface
