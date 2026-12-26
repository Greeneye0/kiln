// SPDX-License-Identifier: MIT
// gate: binder definitions (resolves sigdb + kiln.types layout and syncs TemplateResource replication flags into TemplateInfo)
#include "template_flags.h"

#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_caps.h"

#include <cstring>

namespace kc::gd::template_flags {
namespace {

struct RuntimeState {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
};

RuntimeState& runtime_state() noexcept {
    static auto* r = new RuntimeState;
    return *r;
}

KilnStr kstr(const char* s) noexcept { return {s, std::strlen(s)}; }

void report_cap(const KilnApi* api, KilnOwner owner, bool ok, uint32_t reason, const char* text) noexcept {
    if (!api || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(
        api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    static constexpr char kRow[] = "gamedata.template_flags";
    const char* msg = text ? text : "";
    caps->report(owner, KilnStr{kRow, sizeof kRow - 1}, ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE, reason,
                 KilnStr{msg, std::strlen(msg)});
}

void log_warn(const char* msg, size_t len, void*) noexcept {
    const auto& r = runtime_state();
    if (r.api && r.api->log && msg && len) r.api->log(r.owner, KILN_LOG_WARN, KilnStr{msg, len});
    if (global().faulted()) {
        std::string text(msg ? msg : "", len);
        report_cap(r.api, r.owner, false, KILN_CAP_REASON_FAULTED, text.c_str());
    }
}

bool arm_impl(const KilnApi* api, KilnOwner owner) noexcept {
    auto& rs = runtime_state();
    rs.api = api;
    rs.owner = owner;

    auto fail = [&](uint32_t reason, const char* why) noexcept {
        global().set_unavailable(why, &log_warn, nullptr);
        report_cap(api, owner, false, reason, why);
        return false;
    };

    if (!api || !api->feature || !api->constant) {
        return fail(KILN_CAP_REASON_SYMBOL_MISSING, "KilnApi feature or constant lookup is missing");
    }
    if (!api->feature(kstr("gamedata.template_flags"))) {
        return fail(KILN_CAP_REASON_SYMBOL_MISSING,
                    "sigdb feature gamedata.template_flags did not resolve on this game build");
    }

    Layout l{};
    const auto cst = [&](const char* name, int64_t& out) noexcept {
        return api->constant(kstr(name), &out) == KILN_OK;
    };
    if (!cst("world.storage", l.world_storage) || !cst("gamedata/tmpl.array", l.tmpl_array) ||
        !cst("gamedata/tarr.count", l.tarr_count) || !cst("gamedata/tarr.cap", l.tarr_cap) ||
        !cst("gamedata/tinfo.size", l.tinfo_size) || !cst("gamedata/tinfo.always_relevant", l.tinfo_always_relevant) ||
        !cst("gamedata/tinfo.far_culling", l.tinfo_far_culling) ||
        !cst("gamedata/tinfo.omit_transform", l.tinfo_omit_transform) ||
        !cst("gamedata/tmplres.far_culling", l.tmplres_far_culling) ||
        !cst("gamedata/tmplres.omit_transform", l.tmplres_omit_transform)) {
        return fail(KILN_CAP_REASON_SYMBOL_MISSING, "a TemplateInfo replication-flag layout constant did not resolve");
    }

    if (const KilnTypesApi* types = kiln::game_enum::types(api)) {
        uint64_t far_off = 0, omit_off = 0;
        uint32_t far_sz = 0, omit_sz = 0;
        if (!kiln::game_enum::field(types, "keen::ecs::TemplateResource", "farCulling", &far_off, &far_sz) ||
            far_sz != 1 ||
            !kiln::game_enum::field(types, "keen::ecs::TemplateResource", "omitTransformReplication", &omit_off,
                                    &omit_sz) ||
            omit_sz != 1) {
            return fail(KILN_CAP_REASON_SYMBOL_MISSING,
                        "keen::ecs::TemplateResource farCulling/omitTransformReplication layout does not match kiln.types");
        }
        l.reflected_far_culling = static_cast<int64_t>(far_off);
        l.reflected_omit_transform = static_cast<int64_t>(omit_off);
    }

    global().configure(l, &log_warn, nullptr);
    if (!global().ready()) {
        const std::string why = global().reason();
        report_cap(api, owner, false, KILN_CAP_REASON_SYMBOL_MISSING, why.c_str());
        return false;
    }
    report_cap(api, owner, true, KILN_CAP_REASON_NONE,
               "TemplateResource farCulling and omitTransformReplication edits mirror into live TemplateInfo");
    return true;
}

struct AutoBind {
    AutoBind() noexcept { arm_bridge().arm_fn.store(&arm_impl, std::memory_order_release); }
} g_auto_bind;

}  // namespace
}  // namespace kc::gd::template_flags
