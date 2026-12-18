// SPDX-License-Identifier: MIT
// gate: binder localUi (two displacement bytes of the SKILLS page's purchase burst in skills/TreePageDrawNode, changed
// through kiln.internal.hooks v2 patch_code and read under SEH; KR-G3ZC)
// gate: raw-function reads the sigdb addresses of the burst's reads (skills/TreePageBurst, skills/TreePageBurstX,
// skills/TreePageBurstY) to patch two displacement bytes; no hook and no game call (every address and value is
// instruction-captured per build in sigdb/symbols/client.d/skills-burst.json)
//
// kiln.skills purchase burst (KR-G3ZC, reported by Goose, author of Flameborn Skills), the game side: the sigdb names,
// the switch, the code tables and the capability row. The rules are purchase_burst_logic.h's.
//
// The game draws the 0.5 s burst when a node is bought at the page entry's canvas-local position instead of the node's
// screen-space centre, which skills/TreePageDrawNode stores in the same entry just before: the burst lands off the node.
// Kiln changes the two displacement bytes of the burst's reads, once, at kiln_plugin_main (before the page can draw),
// through kiln.internal.hooks v2 patch_code, so kiln.hooks records the change as Kiln's own (code_state MANAGED; hosted
// ShroudForge reads the exe file's bytes there). A byte change of an operand only: a thread running the old or the
// new read gets a whole instruction either way. Bytes that already read the screen centre (Flameborn Skills' own fix)
// are left alone and never undone; other bytes refuse the fix. skills.page_overflow's detour on DrawNode relocates at
// most 20 bytes of its prologue (safetyhook's buffer holds 32); the site is 0x39e bytes in (purchase_burst_sigdb_test.py).
#include "purchase_burst.h"

#include <windows.h>

#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>

#include "../../core/src/hooks_protect_internal.h"
#include "nlohmann/json.hpp"
#include "purchase_burst_logic.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

namespace kiln::skills::purchase_burst {
namespace {

constexpr const char* kFeature = "skills.purchase_burst";
constexpr const char* kSwitch = "purchaseBurstFix";  // kiln/config/skills.json

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnHooksInternalApi* g_patcher_table = nullptr;
const KilnHooksApi* g_hooks = nullptr;
Patcher g_patcher;

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api) return;
    char buf[640];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > static_cast<int>(sizeof buf) - 1) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

void lower(uint32_t reason, const std::string& why) {
    const auto* caps =
        static_cast<const KilnCapsApi*>(g_api ? g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && caps->report) caps->report(g_owner, str(kFeature), KILN_CAP_UNAVAILABLE, reason, KilnStr{why.data(), why.size()});
}

bool seh_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct GameCode final : Code {
    bool live(uintptr_t at, uint8_t* out, size_t n) override {
        return at && seh_copy(out, reinterpret_cast<const void*>(at), n);
    }
    bool original(uintptr_t at, uint8_t* out, size_t n) override {
        return g_hooks && g_hooks->header.size >= offsetof(KilnHooksApi, read_original) + sizeof(void*) &&
               g_hooks->read_original && g_hooks->read_original(at, out, n) == KILN_OK;
    }
    bool patch(uintptr_t at, uint8_t value, KilnHandle* out) override {
        return g_patcher_table && g_patcher_table->patch_code(g_owner, at, &value, 1, out) == KILN_OK;
    }
    bool unpatch(KilnHandle h) override { return g_patcher_table && g_patcher_table->unpatch_code(h) == KILN_OK; }
};

// The table when it has both v2 members, else nullptr (content/guard_code.h's usable()).
const KilnHooksInternalApi* patcher_table() {
    const auto* t = static_cast<const KilnHooksInternalApi*>(
        g_api->service(KilnStr{KILN_HOOKS_INTERNAL_SERVICE, sizeof(KILN_HOOKS_INTERNAL_SERVICE) - 1}, 2));
    return t && t->header.size >= offsetof(KilnHooksInternalApi, unpatch_code) + sizeof(t->unpatch_code) &&
                   t->patch_code && t->unpatch_code
               ? t
               : nullptr;
}

// kiln/config/skills.json (the config folder: kiln/config, or the active profile's configDir) "purchaseBurstFix":
// false switches the fix off; no file, another value or a file that does not parse leave it on. Nothing throws out of
// it (kiln_plugin_main is a C entry): a path the file system cannot take or an allocation failure leaves it on too.
bool switched_on() {
    char path[1024];
    size_t len = 0;
    if (!g_api->path || g_api->path(KILN_PATH_CONFIG, path, sizeof path, &len) != KILN_OK || len >= sizeof path) return true;
    try {
        std::ifstream file(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), len)) / "skills.json");
        if (!file) return true;
        const auto doc = nlohmann::json::parse(file, nullptr, false);
        const auto it = doc.is_object() ? doc.find(kSwitch) : doc.end();
        return it == doc.end() || !it->is_boolean() || it->get<bool>();
    } catch (...) {
        return true;
    }
}

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(str(n), out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(str(n), out) == KILN_OK; }

const char* load_site(Site* s) {
    if (!sym("skills/TreePageBurst", &s->start) || !sym("skills/TreePageBurstX", &s->x) ||
        !sym("skills/TreePageBurstY", &s->y))
        return "a symbol of skills.purchase_burst is missing";
    if (!cst("skills/page.entry_canvas_x", &s->from_x) || !cst("skills/page.entry_canvas_y", &s->from_y) ||
        !cst("skills/page.entry_centre_x", &s->to_x) || !cst("skills/page.entry_centre_y", &s->to_y))
        return "a constant of skills.purchase_burst is missing";
    if (!s->ok()) return "the burst's sigdb names do not fit together";
    return nullptr;
}

}  // namespace

void init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!api || api->side() != KILN_SIDE_CLIENT) return;  // a dedicated server draws no SKILLS page
    if (!api->feature(str(kFeature))) return;              // the resolver's row says why
    const char* off = "the SKILLS page's purchase highlight draws where the game draws it (off the node)";
    if (!api->feature(str("qualified/skills.purchase_burst"))) {
        const char* why = "skills.purchase_burst is not qualified for this game build (its two bytes were measured on others)";
        logf(KILN_LOG_INFO, "skills: %s: %s", off, why);
        return lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
    }
    if (!switched_on()) {
        std::string why = "switched off by kiln/config/skills.json (\"purchaseBurstFix\": false)";
        // the row then says when the burst is drawn on the node all the same (another module's fix; Kiln reads only)
        Site s;
        GameCode code;
        uint8_t x = 0, y = 0;
        if (!load_site(&s) && code.live(s.x, &x, 1) && code.live(s.y, &y, 1) && x == s.to_x && y == s.to_y)
            why += "; the burst already reads the screen centre (another module's fix), left as it is";
        logf(KILN_LOG_INFO, "skills: purchase highlight: %s", why.c_str());
        return lower(KILN_CAP_REASON_POLICY, why);
    }
    Site site;
    if (const char* why = load_site(&site)) {
        logf(KILN_LOG_WARN, "skills: %s: %s", off, why);
        return lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
    }
    g_patcher_table = patcher_table();
    g_hooks = static_cast<const KilnHooksApi*>(api->service(str(KILN_HOOKS_SERVICE), 2));
    if (!g_patcher_table) {
        // Never written directly: hosted ShroudForge would read an unrecorded byte as another module's change.
        const char* why = "kiln.hooks' internal table (kiln.internal.hooks v2 patch_code) is not there";
        logf(KILN_LOG_WARN, "skills: %s: %s", off, why);
        return lower(KILN_CAP_REASON_SERVICE_MISSING, why);
    }
    GameCode code;
    const Outcome o = g_patcher.apply(code, site);
    const uintptr_t base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const unsigned long long rva = static_cast<unsigned long long>(site.start - base);
    const char* file = o.file_checked ? "checked against the exe file" : "the exe file's code not available to compare";
    if (o.result == Result::Applied || o.result == Result::AlreadyApplied) {
        // the row stays the resolver's (available); kiln.log says whose bytes they are
        logf(KILN_LOG_INFO, "skills: the SKILLS page's purchase highlight draws on the node (skills.purchase_burst %s at "
                            "rva 0x%llx, %s): %s", result_name(o.result), rva, file, o.why.c_str());
        return;
    }
    logf(KILN_LOG_WARN, "skills: %s (skills.purchase_burst %s at rva 0x%llx, %s): %s", off, result_name(o.result), rva,
         file, o.why.c_str());
    switch (o.result) {
        case Result::Conflict:
            // caps' conflict text (kiln_caps.h KILN_CAP_REASON_CONFLICT): the launcher's Conflicts page lists the row
            return lower(KILN_CAP_REASON_CONFLICT, "symbol skills/TreePageBurst: changed by another module (hooked or "
                                                   "patched by someone else); " + o.why);
        case Result::Refused: return lower(KILN_CAP_REASON_SYMBOL_MISSING, o.why);
        default: return lower(KILN_CAP_REASON_FAULTED, o.why);
    }
}

void shutdown() {
    if (!g_patcher.patched()) return;
    GameCode code;
    const Restored r = g_patcher.restore(code);
    logf(KILN_LOG_INFO, "skills: purchase burst: %d byte(s) back to the game's%s", r.restored,
         r.left ? ", the rest left as another module changed them since" : "");
}

}  // namespace kiln::skills::purchase_burst
