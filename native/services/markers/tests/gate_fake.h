// SPDX-License-Identifier: MIT
// A small game for the marker looks' and kinds' glue tests: the features and constants a build has, the hooks a service
// puts on named game functions, and the functions themselves as lambdas. dispatch runs them in the core's order: an
// override or the function, then the afters, with the befores in front.
#ifndef KILN_MARKERS_TEST_GATE_FAKE_H
#define KILN_MARKERS_TEST_GATE_FAKE_H
#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "game_functions/common.g.h"
#include "glue.h"

namespace kmk {
Glue g;
struct ReportRow {
    uint32_t state = 0, reason = 0;
    std::string text;
};
inline std::map<std::string, ReportRow> g_reports;
void logf(int32_t, const char*, ...) {}
void report(const char* name, uint32_t state, uint32_t reason, const char* text) { g_reports[name] = {state, reason, text ? text : ""}; }
}  // namespace kmk

namespace gate_fake {

struct Sub {
    KilnHandle handle;
    KilnGameFuncSubDesc desc;
    KilnGameFuncFn fn;
    void* user;
};
struct Game {
    std::set<std::string> features;
    std::map<std::string, int64_t> constants;
    std::map<uint32_t, std::function<void(KilnCallFrame*)>> functions;  // the ones this build has
    std::set<uint32_t> refuse;                                          // no hook on these
    std::vector<Sub> subs;
    KilnHandle next = 1;
    size_t count(uint32_t id) const { return static_cast<size_t>(std::count_if(subs.begin(), subs.end(), [id](const Sub& s) { return s.desc.func_id == id; })); }
};
inline Game G;
inline KilnGateFunctionsApi g_gate{};
inline KilnApi g_core{};

inline std::string text(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }

inline KilnResult KILN_CALL info(uint32_t id, KilnGameFuncInfo* out) {
    if (!G.functions.count(id)) return KILN_ERR_NOT_FOUND;
    out->state = KILN_GF_STATE_RESOLVED;
    out->address = 0x140000000ull + id;
    return KILN_OK;
}
inline KilnResult KILN_CALL subscribe(KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* user, KilnHandle* out) {
    if (!G.functions.count(d->func_id) || G.refuse.count(d->func_id)) return KILN_ERR_UNAVAILABLE;
    KilnGameFuncSubDesc desc{};
    std::memcpy(&desc, d, std::min<size_t>(d->size, sizeof desc));
    *out = G.next++;
    G.subs.push_back({*out, desc, fn, user});
    return KILN_OK;
}
inline KilnResult KILN_CALL unsubscribe(KilnHandle h) {
    for (auto it = G.subs.begin(); it != G.subs.end(); ++it)
        if (it->handle == h) {
            if (it->desc.destroy_user && it->user) it->desc.destroy_user(it->user);
            G.subs.erase(it);
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}
inline KilnResult KILN_CALL call(KilnOwner, uint32_t id, KilnCallFrame* frame) {
    const auto it = G.functions.find(id);
    if (it == G.functions.end()) return KILN_ERR_UNAVAILABLE;
    it->second(frame);
    return KILN_OK;
}
inline KilnResult KILN_CALL call_original(KilnGameFuncCall* c) {
    c->flags |= KILN_GF_CALL_ORIG_CALLED;
    return call(0, c->func_id, c->frame);
}
inline KilnResult KILN_CALL dispatch(uint32_t id, KilnCallFrame* frame, uintptr_t caller) {
    KilnGameFuncCall c{};
    c.size = sizeof c;
    c.func_id = id;
    c.frame = frame;
    c.caller = caller;
    const auto run = [&](uint32_t phase) {
        bool any = false;
        const std::vector<Sub> subs = G.subs;
        for (const Sub& s : subs)
            if (s.desc.func_id == id && s.desc.phase == phase) {
                c.handle = s.handle;
                s.fn(&c, s.user);
                any = true;
            }
        return any;
    };
    run(KILN_GF_PHASE_BEFORE);
    try {
        if (!run(KILN_GF_PHASE_OVERRIDE)) call(0, id, frame);
    } catch (...) {
        c.flags |= KILN_GF_CALL_UNWINDING;
        run(KILN_GF_PHASE_AFTER);
        throw;
    }
    run(KILN_GF_PHASE_AFTER);
    return KILN_OK;
}
inline bool KILN_CALL feature(KilnStr n) { return G.features.count(text(n)) != 0; }
inline KilnResult KILN_CALL constant(KilnStr n, int64_t* out) {
    const auto it = G.constants.find(text(n));
    if (it == G.constants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}

// A hook of ours faulted: the core takes it out and tells its owner.
inline void fault(uint32_t id) {
    for (size_t i = 0; i < G.subs.size(); ++i)
        if (G.subs[i].desc.func_id == id) {
            const Sub s = G.subs[i];
            G.subs.erase(G.subs.begin() + static_cast<std::ptrdiff_t>(i));
            if (s.desc.on_disabled) s.desc.on_disabled(s.handle, s.user);
            if (s.desc.destroy_user && s.user) s.desc.destroy_user(s.user);
            return;
        }
}

inline void start() {
    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.info = &info;
    g_gate.subscribe = &subscribe;
    g_gate.unsubscribe = &unsubscribe;
    g_gate.call = &call;
    g_gate.call_original = &call_original;
    g_gate.invoke_hook_for_test = &dispatch;
    g_core.size = sizeof g_core;
    g_core.abi_version = KILN_ABI_VERSION;
    g_core.feature = &feature;
    g_core.constant = &constant;
    kmk::g.api = &g_core;
    kmk::g.owner = 1;
    kmk::g.side = KILN_SIDE_CLIENT;
    kmk::g.client_post = true;
    kiln::gate::functions::bind(&g_gate);
}
inline void stop() {
    while (!G.subs.empty()) unsubscribe(G.subs.back().handle);
}

}  // namespace gate_fake
#endif
