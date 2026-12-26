// SPDX-License-Identifier: MIT
// native-raw: a native mod on the Native tier through the Gate (DESIGN 5.1, owner decision D7), and its own check. Game
// memory is reached through kiln.gate (raw entries: an owner, the bytes before and after, the memory's class, Conflicts,
// rollback) or kiln.hooks' memory members, which answer through the same raw tier. It writes only memory it allocated
// itself (private heap: the class the game's own heap has), never the game's; each check is one kiln.log line
// "native-raw: <check> PASS|FAIL ...", and the Gate's report rows of this mod are written there too.
//  step 20  a probe owner (generation 1) queues a Gate raw write; the old kiln.hooks write (no owner) from another thread
//           lands at once; write_owned of this mod ("gate": 1 in native.json) from another thread waits for the turn
//  step 23  the queued writes landed at the Gate's turn; the report names each owner; the probe owner goes (an unload)
//  step 27  the probe's write is reverted (compare-before-write), the ownerless old write stays (nothing to revert for)
#include <windows.h>

#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>

#include "kiln_native.h"
#include "services/kiln_gate.h"
#include "services/kiln_hooks.h"

namespace {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0, g_probe = 0;
const KilnGateApi* g_gate = nullptr;
const KilnHooksApi* g_hooks = nullptr;
unsigned char* g_buf = nullptr;
unsigned long long g_steps = 0;
uint64_t g_ticket = 0;
constexpr uint32_t kFill = 0xA5A5A5A5u;

void say(const std::string& text) { g_api->log(g_owner, KILN_LOG_INFO, KilnStr{text.data(), text.size()}); }

void line(bool ok, const char* check, const char* fmt, ...) {
    char detail[400];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(detail, sizeof detail, fmt, ap);
    va_end(ap);
    say(std::string("native-raw: ") + check + (ok ? " PASS " : " FAIL ") + detail);
}

uint32_t at(size_t off) {
    uint32_t v = 0;
    std::memcpy(&v, g_buf + off, 4);
    return v;
}
std::string addr(size_t off, size_t n) {
    char b[64];
    std::snprintf(b, sizeof b, "addr:0x%llx:%zu", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(g_buf) + off), n);
    return b;
}

// the objects of the report's array `name` that mention this mod or this buffer, one kiln.log line each
void dump(const char* when, const char* name) {
    size_t len = 0;
    g_gate->report_json(nullptr, 0, &len);
    std::string r(len + 1, '\0');
    if (g_gate->report_json(r.data(), r.size(), &len) != KILN_OK) return say("native-raw: no Gate report");
    r.resize(len);
    const std::string key = std::string("\"") + name + "\":[";
    const size_t start = r.find(key);
    if (start == std::string::npos) return;
    const std::string base = addr(0, 0).substr(0, 14);  // the buffer's page: "addr:0x" + its first hex digits
    int depth = 0;
    size_t obj = 0;
    for (size_t i = start + key.size(); i < r.size(); ++i) {
        const char c = r[i];
        if (c == '"') {  // skip strings
            for (++i; i < r.size() && r[i] != '"'; ++i)
                if (r[i] == '\\') ++i;
            continue;
        }
        if (c == '{' && depth++ == 0) obj = i;
        if (c == '}' && --depth == 0) {
            const std::string o = r.substr(obj, i - obj + 1);
            if (o.find("native-raw") != std::string::npos || o.find(base) != std::string::npos)
                say(std::string("native-raw: report ") + when + " " + name + " " + o.substr(0, 420));
        }
        if (c == ']' && depth == 0) break;
    }
}

uint64_t gate_raw_write(KilnOwner owner, size_t off, uint32_t value) {
    const std::string ref = "raw[" + addr(off, 4) + "]";
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_RAW_WRITE;
    w.ref = KilnStr{ref.data(), ref.size()};
    w.value.type = KILN_CV_INT;
    w.value.i = value;
    static constexpr char kSource[] = "native-raw probe";
    w.source = KilnStr{kSource, sizeof kSource - 1};
    uint64_t t = 0;
    return g_gate->write(owner, &w, &t) == KILN_OK ? t : 0;
}

void step20() {
    g_buf = static_cast<unsigned char*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    if (!g_buf) return say("native-raw: FAIL no memory");
    std::memset(g_buf, 0xA5, 4096);
    // a probe owner built for the Gate: its raw write is queued for the Gate's turn
    static constexpr char kProbe[] = "native:native-raw-probe";
    g_probe = g_api->owner_create(KilnStr{kProbe, sizeof kProbe - 1});
    g_gate->declare_generation(g_probe, KILN_GATE_GEN_STACK);
    g_ticket = gate_raw_write(g_probe, 0, 0x11223344u);
    line(g_ticket != 0 && at(0) == kFill, "gate-raw-queued", "a Gate raw write of the probe (generation 1) waits for the turn: %08x", at(0));
    // the old kiln.hooks write (no owner) from another thread: it lands when it is made, as before the Gate
    bool landed = false;
    KilnResult wrc = KILN_ERR_INTERNAL;
    std::thread([&] {
        const uint32_t v = 0x55667788u;
        wrc = g_hooks->write(reinterpret_cast<uintptr_t>(g_buf) + 8, &v, 4);
        landed = at(8) == v;
    }).join();
    line(wrc == KILN_OK && landed, "old-write-at-once", "kiln.hooks write off the world thread landed before it returned (rc %d)", wrc);
    uint32_t r = 0;
    const KilnResult rrc = g_hooks->read(reinterpret_cast<uintptr_t>(g_buf) + 8, &r, 4);
    line(rrc == KILN_OK && r == 0x55667788u, "old-read", "kiln.hooks read: %08x (rc %d)", r, rrc);
    line(g_hooks->read(0x10, &r, 4) == KILN_ERR_NOT_FOUND, "old-read-unmapped", "kiln.hooks read of unmapped memory: KILN_ERR_NOT_FOUND as before");
    // this mod's own write: "gate": 1 in native.json makes it generation 1, so write_owned is the Gate's queued write
    if (g_hooks->header.size >= offsetof(KilnHooksApi, read_owned) + sizeof(void*)) {
        KilnResult orc = KILN_ERR_INTERNAL;
        uint32_t right_after = 0;
        std::thread([&] {
            const uint32_t v = 0x99AABBCCu;
            orc = g_hooks->write_owned(g_owner, reinterpret_cast<uintptr_t>(g_buf) + 12, &v, 4);
            right_after = at(12);
        }).join();
        line(orc == KILN_OK && right_after == kFill, "write-owned-gen1-queued",
             "write_owned of a generation-1 mod (native.json gate 1) off the world thread waits for the turn: %08x (rc %d)",
             right_after, orc);
        uint32_t v = 0;
        const KilnResult vrc = g_hooks->read_owned(g_owner, reinterpret_cast<uintptr_t>(g_buf) + 8, &v, 4);  // before line()
        line(vrc == KILN_OK && v == 0x55667788u, "read-owned", "read_owned: a Gate raw view of this mod: %08x (rc %d)", v, vrc);
    } else {
        say("native-raw: FAIL kiln.hooks has no write_owned/read_owned (an older core)");
    }
}

void step23() {
    KilnGateResult res{};
    res.size = sizeof res;
    const KilnResult rc = g_gate->result(g_ticket, &res);
    line(rc == KILN_OK && res.outcome == KILN_GATE_APPLIED && at(0) == 0x11223344u, "gate-raw-applied",
         "the probe's raw write landed at the Gate's turn: %08x (outcome %u, before %llx)", at(0), res.outcome,
         static_cast<unsigned long long>(res.before.i));
    line(at(12) == 0x99AABBCCu, "write-owned-applied", "this mod's write_owned landed at the turn: %08x", at(12));
    dump("after-turn", "raw");
    g_api->owner_revoke(g_probe);  // the probe owner goes, as a mod's owner goes at its unload
    say("native-raw: the probe owner is revoked (its unload)");
}

void step27() {
    line(at(0) == kFill, "gate-raw-reverted", "the probe's raw write is reverted at its owner's removal: %08x", at(0));
    line(at(8) == 0x55667788u, "old-write-kept", "the ownerless kiln.hooks write stays (nothing to revert for, as before): %08x", at(8));
    line(at(12) == 0x99AABBCCu, "write-owned-stays", "this mod's own write stays while it is loaded: %08x", at(12));
    dump("after-removal", "raw");
    dump("after-removal", "removed");
    say("native-raw: done");
}

void KILN_CALL on_pre(const KilnTickInfo*, void*) {
    if (!g_gate || !g_hooks) return;
    ++g_steps;
    if (g_steps == 20) step20();
    else if (g_steps == 23 && g_buf) step23();
    else if (g_steps == 27 && g_buf) step27();
}
}  // namespace

extern "C" __declspec(dllexport) int KILN_CALL kiln_native_init(const KilnNativeContext* ctx) {
    if (!KILN_NATIVE_CONTEXT_HAS_V1(ctx)) return KILN_NATIVE_INIT_UNSUPPORTED;
    g_api = ctx->api;
    g_owner = ctx->owner;
    if (!ctx->hooks_enabled) return say("native-raw: hooks are off: nothing to do"), KILN_NATIVE_INIT_OK;
    g_gate = static_cast<const KilnGateApi*>(g_api->service(KilnStr{KILN_GATE_SERVICE, sizeof(KILN_GATE_SERVICE) - 1}, KILN_GATE_VERSION));
    g_hooks = static_cast<const KilnHooksApi*>(g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    if (!g_gate || !g_hooks) return say("native-raw: FAIL no kiln.gate or kiln.hooks"), KILN_NATIVE_INIT_OK;
    KilnHandle h = 0;
    const KilnResult rc = g_api->subscribe_world_tick(g_owner, KILN_WORLD_SERVER, KILN_TICK_PRE, &on_pre, nullptr, &h);
    say(rc == KILN_OK ? "native-raw: on the server world's tick" : "native-raw: FAIL no world tick");
    return KILN_NATIVE_INIT_OK;
}
