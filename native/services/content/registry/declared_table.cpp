// SPDX-License-Identifier: MIT
// kiln.registry.declared v1's C table (declared_table.h; kiln_registry_declared.h).
#include "declared_table.h"

#include <cstring>
#include <mutex>

#include "live_table.h"

namespace kc::registry::declared {

namespace {

using stage::copy_out;
using stage::report_out;
using stage::str;
using stage::str_ok;

TableEnv g_env;
Host* g_host = nullptr;

constexpr size_t kMaxName = 1024;

std::string dump(const json& j) { return j.dump(-1, ' ', false, json::error_handler_t::replace); }

// KILN_OK and *mod its mod id; REVOKED; INVALID_ARGUMENT (0, no mod id: a Kiln owner gets "kiln" only with kiln_own).
KilnResult owner_mod(KilnOwner owner, std::string* mod, bool* kiln_own) {
    *kiln_own = false;
    if (!owner || !g_env.bound_mod) return KILN_ERR_INVALID_ARGUMENT;
    bool revoked = false;
    *mod = g_env.bound_mod(owner, &revoked);
    if (revoked) return KILN_ERR_REVOKED;
    // Kiln's own owners first: a Kiln component's id ("kiln.registry.declared") also has a mod id's shape (lab: Kiln.Blocks'
    // kiln:* entries were refused as another mod's)
    if (g_env.owner_text && kiln_owner(g_env.owner_text(owner))) {
        *mod = "kiln";
        *kiln_own = true;
    }
    return mod->empty() ? KILN_ERR_INVALID_ARGUMENT : KILN_OK;
}

const Schema& known() {
    static const Schema none;
    const Schema* s = g_env.known ? g_env.known() : nullptr;
    return s ? *s : none;
}

KilnResult KILN_CALL t_declare(KilnOwner owner, KilnStr doc, char* report, size_t cap, size_t* out_len) {
    if (!str_ok(doc, kMaxSchemaBytes) || (!report && cap)) return KILN_ERR_INVALID_ARGUMENT;
    std::string mod;
    bool kiln_own = false;
    const KilnResult rc = owner_mod(owner, &mod, &kiln_own);
    if (rc != KILN_OK) {
        report_out(dump({{"ok", false}, {"errors", {rc == KILN_ERR_REVOKED ? "the owner is revoked" : "the owner has no mod id Kiln can bind it to"}}}), report, cap, out_len);
        return rc;
    }
    std::vector<std::string> errors;
    const bool staged = g_host->staged();
    const json j = json::parse(str(doc), nullptr, false, true);
    std::string name = j.is_object() && j.contains("registry") && j["registry"].is_string() ? j["registry"].get<std::string>() : std::string();
    const bool existed = !name.empty() && g_host->declared(name);
    const bool ok = g_host->declare_text(str(doc), mod, "code:" + mod, owner, kiln_own, known(), &errors);
    json rep = {{"ok", ok}, {"errors", errors}};
    if (ok && !name.empty()) {
        if (const auto found = g_host->find(name); found && !found->warnings.empty()) rep["warnings"] = found->warnings;
    }
    report_out(dump(rep), report, cap, out_len);
    if (ok) return KILN_OK;
    return staged && existed ? KILN_ERR_UNAVAILABLE : KILN_ERR_INVALID_ARGUMENT;
}

KilnResult KILN_CALL t_entries(KilnOwner owner, KilnStr registry, KilnStr entries, char* report, size_t cap, size_t* out_len) {
    if (!str_ok(registry, kMaxName) || !str_ok(entries, kMaxEntriesBytes) || (!report && cap)) return KILN_ERR_INVALID_ARGUMENT;
    std::string mod;
    bool kiln_own = false;
    const KilnResult rc = owner_mod(owner, &mod, &kiln_own);
    if (rc != KILN_OK) return report_out(dump({{"ok", false}, {"error", "the owner cannot give entries"}}), report, cap, out_len), rc;
    const std::string reg = str(registry);
    if (!g_host->declared(reg)) return report_out(dump({{"ok", false}, {"error", "no declared registry " + reg}}), report, cap, out_len), KILN_ERR_NOT_FOUND;
    const json j = json::parse(str(entries), nullptr, false);
    std::string why;
    const bool ok = !j.is_discarded() && g_host->provide(reg, mod, kiln_own, j, &why);
    if (j.is_discarded()) why = "the entries are not JSON";
    report_out(ok ? dump({{"ok", true}}) : dump({{"ok", false}, {"error", why}}), report, cap, out_len);
    return ok ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

KilnResult KILN_CALL t_resolved(KilnStr registry, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(registry, kMaxName) || (!buf && cap)) return KILN_ERR_INVALID_ARGUMENT;
    const auto text = g_host->resolved_text(str(registry));
    return text ? copy_out(*text, buf, cap, out_len) : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_read(uint32_t view, KilnStr registry, KilnStr id, KilnStr field, char* buf, size_t cap, size_t* out_len) {
    if (!str_ok(registry, kMaxName) || !str_ok(id, kMaxName) || !str_ok(field, kMaxName) || (!buf && cap)) return KILN_ERR_INVALID_ARGUMENT;
    std::string text;
    const int rc = g_host->read(view, str(registry), str(id), str(field), &text);
    return rc == KILN_OK ? copy_out(text, buf, cap, out_len) : static_cast<KilnResult>(rc);
}

KilnResult KILN_CALL t_change(KilnOwner owner, KilnStr ir, KilnHandle* out, char* report, size_t cap, size_t* out_len) {
    if (out) *out = 0;
    if (!str_ok(ir, 16u * 1024u * 1024u) || (!report && cap)) return KILN_ERR_INVALID_ARGUMENT;
    std::string mod;
    bool kiln_own = false;
    const KilnResult rc = owner_mod(owner, &mod, &kiln_own);
    if (rc != KILN_OK || kiln_own) {
        report_out(dump({{"accepted", 0}, {"refused", json::array()}, {"error", rc == KILN_ERR_REVOKED ? "the owner is revoked" : "the owner has no mod id"}}), report, cap, out_len);
        return rc == KILN_OK ? KILN_ERR_INVALID_ARGUMENT : rc;
    }
    uint64_t h = 0;
    std::string rep;
    const int r = g_host->change(owner, mod, str(ir), &h, &rep);
    if (out) *out = h;
    report_out(rep, report, cap, out_len);
    return static_cast<KilnResult>(r);
}

KilnResult KILN_CALL t_revert(KilnOwner owner, KilnHandle change) {
    if (!owner || !change) return KILN_ERR_INVALID_ARGUMENT;
    return static_cast<KilnResult>(g_host->revert(owner, change));  // review-gate-g13 R3: the owner's own change only
}

struct SubCtx {
    KilnRegistryDeclaredFn fn;
    void* user;
    uint64_t handle = 0;
};

KilnResult KILN_CALL t_subscribe(KilnOwner owner, KilnStr registry, KilnRegistryDeclaredFn fn, void* user, KilnHandle* out) {
    if (!owner || !fn || !out || !str_ok(registry, kMaxName) || registry.len == 0) return KILN_ERR_INVALID_ARGUMENT;
    std::string mod;
    bool kiln_own = false;
    if (const KilnResult rc = owner_mod(owner, &mod, &kiln_own); rc == KILN_ERR_REVOKED) return rc;
    const std::string reg = str(registry);
    if (reg != "*" && !g_host->declared(reg)) return KILN_ERR_NOT_FOUND;
    auto ctx = std::make_shared<SubCtx>(SubCtx{fn, user, 0});
    *out = g_host->subscribe(owner, reg, [ctx](const std::string& name, const std::string& text, uint64_t g) {
        if (!ctx->fn) return;
        const bool clean = g_env.call ? g_env.call(ctx->fn, KilnStr{name.data(), name.size()}, KilnStr{text.data(), text.size()}, g, ctx->user)
                                      : (ctx->fn(KilnStr{name.data(), name.size()}, KilnStr{text.data(), text.size()}, g, ctx->user), true);
        if (!clean) {
            ctx->fn = nullptr;
            if (ctx->handle) g_host->unsubscribe(ctx->handle);
        }
    });
    ctx->handle = *out;
    return KILN_OK;
}

KilnResult KILN_CALL t_unsubscribe(KilnHandle h) { return g_host->unsubscribe(h) ? KILN_OK : KILN_ERR_NOT_FOUND; }

KilnResult KILN_CALL t_list(char* buf, size_t cap, size_t* out_len) {
    if (!buf && cap) return KILN_ERR_INVALID_ARGUMENT;
    json j = {{"declared", g_host->list_json()}, {"report", g_host->report_json()}};
    return copy_out(dump(j), buf, cap, out_len);
}

const KilnRegistryDeclaredApi kTable = {
    {sizeof(KilnRegistryDeclaredApi), KILN_REGISTRY_DECLARED_VERSION},
    &t_declare, &t_entries, &t_resolved, &t_read, &t_change, &t_revert, &t_subscribe, &t_unsubscribe, &t_list,
};

}  // namespace

bool kiln_owner(const std::string& t) {
    return t.rfind("service:", 0) == 0 || t == "host" || t == "kiln" || t.rfind("kiln.", 0) == 0 || t.rfind("kiln-", 0) == 0;
}

const KilnRegistryDeclaredApi* table(const TableEnv& env, Host* host) {
    g_env = env;
    g_host = host;
    return &kTable;
}

}  // namespace kc::registry::declared
