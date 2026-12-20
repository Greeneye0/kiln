// SPDX-License-Identifier: MIT
// The real service's row, with no Windows or GPU. shader_swap's driver callbacks are exercised by surface_shader_test.
#include <cstdio>
#include <string_view>

#include "../cook/vfxcook.h"
#include "../surface.h"
#include "services/kiln_caps.h"
#include "services/kiln_ui.h"

namespace kvx {
void vlog(int, const char*, ...) {}
}

namespace {
KilnCapsApi caps{};
bool ui = false;
bool refuse_during_report = false;
KilnServiceHeader renderer{sizeof(KilnServiceHeader), KILN_UI_VERSION};
uint32_t state, reason;
std::string message;
int errors;

void check(bool ok, const char* what) {
    if (ok) return;
    std::fprintf(stderr, "surface state: %s (row %u/%u: %s)\n", what, state, reason, message.c_str());
    ++errors;
}

KilnResult KILN_CALL report(KilnOwner owner, KilnStr name, uint32_t s, uint32_t r, KilnStr why) {
    check(owner == 17 && std::string_view(name.ptr, name.len) == "vfx.surface_transparent", "wrong row or owner");
    // Model a second variant's refusal between snapshot and publication of the first pipeline's success.
    if (refuse_during_report && s == KILN_CAP_AVAILABLE)
        kvx::surface::table()->report(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_FAULTED, "driver refused");
    state = s;
    reason = r;
    message.assign(why.ptr, why.len);
    return KILN_OK;
}

const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string_view id(name.ptr, name.len);
    if (id == KILN_CAPS_SERVICE) return &caps;
    if (id == KILN_UI_SERVICE && ui) return &renderer;
    return nullptr;
}
}  // namespace

int main() {
    using namespace kvx::surface;
    KilnApi api{};
    api.service = &service;
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    caps.header = {sizeof caps, 1};
    caps.report = &report;
    start(&api, 17);
    const auto* t = table();
    const auto& source = kvb::linkable_surface();
    const kvb::Bytes bytes(source.data, source.data + source.size);
    check(state == KILN_CAP_PENDING, "before the build");
    publish(bytes, 1, 1);
    check(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_SERVICE_MISSING, "missing kiln.ui");
    forget();
    ui = true;
    kvb::CookOptions settings;
    kvb::CookResult built;
    built.materials.emplace_back();  // opaque only
    publish_build(built, settings);
    check(state == KILN_CAP_PENDING, "no transparent materials");
    built.materials.emplace_back().effect = kvb::kEffectGrid;
    built.materials.back().mod = "example";
    publish_build(built, settings);
    check(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_FAULTED, "all hooks refused");
    settings.skip_shader_mods.insert("example");
    publish_build(built, settings);
    check(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_POLICY, "all hooks disabled by mod");
    settings.skip_shaders = true;
    publish_build(built, settings);
    check(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_POLICY && message.find("shaders\": false") != std::string::npos,
          "shaders off globally");
    settings.skip_shaders = false;
    built.materials.emplace_back().effect = kvb::kEffectGrid;
    built.materials.back().mod = "another";
    publish_build(built, settings);
    check(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_FAULTED, "the enabled mod was refused");
    built.surface_module = bytes;
    built.surface.cases = built.surface.hooks = 1;
    publish_build(built, settings);
    check(state == KILN_CAP_PENDING, "a linked hook still waits for a pipeline even when another mod opted out");
    publish(bytes, 2, 1);
    KilnVfxSurfaceStatus status{};
    status.size = sizeof status;
    check(t->status(&status) == KILN_OK && status.bytes == bytes.size() && status.cases == 2 && status.hooks == 1, "served module");
    t->report(KILN_VFX_SURFACE_GRAFTED, 0, "");
    check(state == KILN_CAP_PENDING, "not active before a pipeline");
    t->report(KILN_VFX_SURFACE_RUNS, 0, "");
    check(state == KILN_CAP_AVAILABLE, "active pipeline");
    forget();
    check(t->status(&status) == KILN_OK && status.bytes == 0 && status.cases == 0, "rollback");
    publish({}, 0, 0);
    t->report(KILN_VFX_SURFACE_RUNS, 0, "");
    check(state == KILN_CAP_PENDING, "no stale runs after rollback");
    publish(bytes, 1, 1);
    refuse_during_report = true;
    t->report(KILN_VFX_SURFACE_RUNS, 0, "");
    check(state == KILN_CAP_UNAVAILABLE, "an older report cannot overwrite a refusal");
    t->report(KILN_VFX_SURFACE_RUNS, 0, "");
    t->report(KILN_VFX_SURFACE_OFF, KILN_CAP_REASON_POLICY, "later");
    check(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_FAULTED &&
              message.find("driver refused") != std::string::npos, "first failed variant stays off");
    return errors ? 1 : 0;
}
