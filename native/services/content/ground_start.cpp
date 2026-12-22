// SPDX-License-Identifier: MIT
// gate: binder definitions (resolves sigdb and kiln.types layout for startsOnGround template clones, DESIGN.md 4.5)
#include "ground_start.h"

#include "kiln_api.h"
#include "kiln_game_enum.hpp"

#include <cstring>

namespace kc::gd::ground_start {
namespace {

struct RuntimeLog {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
};

RuntimeLog& runtime_log() noexcept {
    static auto* r = new RuntimeLog;
    return *r;
}

KilnStr kstr(const char* s) noexcept { return {s, std::strlen(s)}; }

void log_warn(const char* msg, size_t len, void*) noexcept {
    const auto& r = runtime_log();
    if (r.api && r.api->log && msg && len) r.api->log(r.owner, KILN_LOG_WARN, KilnStr{msg, len});
}

bool arm_impl(const KilnApi* api, KilnOwner owner) noexcept {
    auto& rl = runtime_log();
    rl.api = api;
    rl.owner = owner;

    if (!api || !api->feature || !api->constant) {
        global().set_unavailable("KilnApi feature or constant lookup is missing", &log_warn, nullptr);
        return false;
    }
    if (!api->feature(kstr("gamedata.template_dynamic_spans"))) {
        global().set_unavailable("sigdb feature gamedata.template_dynamic_spans did not resolve on this game build",
                                 &log_warn, nullptr);
        return false;
    }

    Layout l{};
    const auto cst = [&](const char* name, int64_t& out) noexcept {
        return api->constant(kstr(name), &out) == KILN_OK;
    };
    if (!cst("gamedata/tmplinfo.dyn_spans", l.dyn_spans) ||
        !cst("gamedata/tmplinfo.dyn_span_shift", l.dyn_span_shift) ||
        !cst("world/registry.components", l.reg_components) ||
        !cst("content/hmap.bits", l.hm_bits) ||
        !cst("content/hmap.capacity", l.hm_cap) ||
        !cst("content/hmap.keys", l.hm_keys) ||
        !cst("content/hmap.values", l.hm_values) ||
        !cst("content/hmap.count", l.hm_count)) {
        global().set_unavailable("a template dynamic-span or component-map layout constant did not resolve", &log_warn,
                                 nullptr);
        return false;
    }
    int64_t reg_templates = -1;
    if (cst("world/registry.templates", reg_templates)) l.reg_templates = reg_templates;

    const KilnTypesApi* types = kiln::game_enum::types(api);
    if (!types) {
        global().set_unavailable("kiln.types is unavailable", &log_warn, nullptr);
        return false;
    }

    const KilnType* df_ty = types->type_by_name(kstr("keen::ecs::DynamicFlying"));
    KilnTypeInfo df_info{};
    df_info.size = sizeof df_info;
    if (!df_ty || types->type_info(df_ty, &df_info) != KILN_OK || df_info.kind != KILN_TYPE_STRUCT ||
        df_info.hash == 0) {
        global().set_unavailable("keen::ecs::DynamicFlying is missing from kiln.types", &log_warn, nullptr);
        return false;
    }
    l.dynamic_flying_hash = df_info.hash;
    l.dynamic_flying_size = df_info.type_size;
    if (l.dynamic_flying_size != kBlockSize) {
        global().set_unavailable("keen::ecs::DynamicFlying is not 32 bytes on this game build", &log_warn, nullptr);
        return false;
    }

    uint64_t state_off = 0;
    uint32_t state_sz = 0;
    if (!kiln::game_enum::field(types, "keen::ecs::DynamicFlying", "state", &state_off, &state_sz) ||
        state_sz != 1 || state_off >= kBlockSize) {
        global().set_unavailable("keen::ecs::DynamicFlying.state layout does not match", &log_warn, nullptr);
        return false;
    }
    l.state_offset = static_cast<uint32_t>(state_off);
    l.state_size = state_sz;

    const int64_t none_v = kiln::game_enum::value(types, "keen::ecs::FlyingState", "None");
    const int64_t not_flying_v = kiln::game_enum::value(types, "keen::ecs::FlyingState", "NotFlying");
    if (none_v < 0 || none_v > 255 || not_flying_v < 0 || not_flying_v > 255 || none_v == not_flying_v) {
        global().set_unavailable("keen::ecs::FlyingState enum values are missing", &log_warn, nullptr);
        return false;
    }
    l.state_none = static_cast<uint8_t>(none_v);
    l.state_not_flying = static_cast<uint8_t>(not_flying_v);

    if (const KilnType* f_ty = types->type_by_name(kstr("keen::ecs::Flying"))) {
        KilnTypeInfo fi{};
        fi.size = sizeof fi;
        if (types->type_info(f_ty, &fi) == KILN_OK && fi.hash != 0) l.flying_hash = fi.hash;
    }

    if (!l.valid()) {
        global().set_unavailable("template dynamic-span layout failed validation", &log_warn, nullptr);
        return false;
    }

    global().configure(l, &log_warn, nullptr);
    return true;
}

struct AutoBind {
    AutoBind() noexcept { arm_bridge().arm_fn.store(&arm_impl, std::memory_order_release); }
} g_auto_bind;

}  // namespace
}  // namespace kc::gd::ground_start
