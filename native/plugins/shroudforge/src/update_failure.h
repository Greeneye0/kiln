// SPDX-License-Identifier: MIT
#pragma once
// Why ShroudForge's mods loop stopped (plugin.cpp run_loop): which of the loop's two calls failed and how, in the words
// kiln.log and shroudforge.json ("failure", "reason") carry.
//   KfcRuntimeTick      the native runtime's tick (kfc-runtime.dll)
//   shroudforge_update  the Rust runtime's update (shroudforge-runtime.dll), which runs the Lua mods' on_update, the
//                       native calls they make (kfc-runtime.dll, a mod's own DLL) and ShroudForge's own services
// How: a fault Kiln's SEH guard caught (its exception code; for an access violation the access and its address; the
// module and offset of the faulting instruction), or shroudforge_update returning false, which a ShroudForge runtime
// does when it caught a Rust panic inside its update (embedded.rs; the fork's Kiln layer logs that panic, kiln/abi/
// update_step.h). "step": what the runtime's update was doing, from that header's optional export.
// KR-4HAR (2026-12-19, 0.2.0-dev.33.17, bundled ShroudForge 1.8.5): kiln.log said only "ShroudForge's runtime update
// failed: its Lua runtime stops (Kiln runs on)" and ShroudForge's log nothing, so the report could not tell which.
// No Windows calls here (plugin.cpp finds the module of an address): tests/update_failure_test.cpp runs on Linux.
#include <cstdint>
#include <cstdio>
#include <string>

namespace ksf::update_failure {

enum class Call { tick, update };
enum class How { fault, returned_false };

// What the guard's filter copied from the exception record: ExceptionCode, ExceptionAddress, NumberParameters and the
// first two ExceptionInformation words (for an access violation: 0 read, 1 write, 8 execute; then the address).
struct Fault {
    uint32_t code = 0;
    uint64_t address = 0;
    uint32_t params = 0;
    uint64_t info[2] = {};
};

// The module that holds the faulting address: its file name (no folder) and the offset from its base. An empty module
// name: no module holds the address (generated code, a freed DLL, or a jump to nowhere).
struct Where {
    std::string module;
    uint64_t offset = 0;
};

struct Failure {
    Call call = Call::update;
    How how = How::returned_false;
    Fault fault;
    Where where;
    std::string step;     // clean_step of what the runtime's update was in ("" when the runtime does not say)
    uint64_t turn = 0;    // the loop's turn that failed, 1 = the first
    double seconds = 0;   // since the runtime was ready
};

inline std::string hex(uint64_t v) {
    char text[24];
    std::snprintf(text, sizeof text, "0x%llX", static_cast<unsigned long long>(v));
    return text;
}

inline std::string code_hex(uint32_t code) {
    char text[16];
    std::snprintf(text, sizeof text, "0x%08X", code);
    return text;
}

// The Windows exception codes a runtime's call can end with; nullptr for any other.
inline const char* exception_name(uint32_t code) {
    switch (code) {
    case 0xC0000005: return "access violation";
    case 0xC0000006: return "in-page error";
    case 0xC000001D: return "illegal instruction";
    case 0xC000008C: return "array bounds exceeded";
    case 0xC000008E: return "float division by zero";
    case 0xC0000094: return "integer division by zero";
    case 0xC0000095: return "integer overflow";
    case 0xC0000096: return "privileged instruction";
    case 0xC00000FD: return "stack overflow";
    case 0xC0000374: return "heap corruption";
    case 0xC0000409: return "stack buffer overrun";
    case 0x80000003: return "breakpoint";
    case 0xE06D7363: return "C++ exception";  // MSVC's code; a Rust panic unwinds on Windows as one too
    default: return nullptr;
    }
}

inline const char* call_name(Call c) { return c == Call::tick ? "KfcRuntimeTick" : "shroudforge_update"; }
inline const char* how_name(How h) { return h == How::fault ? "fault" : "returned false"; }

// "read of 0x10" for an access violation (or an in-page error) with its two words, else "".
inline std::string access(const Fault& f) {
    if ((f.code != 0xC0000005 && f.code != 0xC0000006) || f.params < 2) return {};
    const char* op = f.info[0] == 0 ? "read" : f.info[0] == 1 ? "write" : f.info[0] == 8 ? "execute" : "access";
    return std::string(op) + " of " + hex(f.info[1]);
}

inline std::string where_text(const Fault& f, const Where& w) {
    return w.module.empty() ? hex(f.address) + " (in no module)" : w.module + "+" + hex(w.offset);
}

// "exception 0xC0000005 (access violation: read of 0x10) at kfc-runtime.dll+0x1A2B3C"
inline std::string describe(const Fault& f, const Where& w) {
    std::string detail;
    if (const char* name = exception_name(f.code)) detail = name;
    if (const std::string a = access(f); !a.empty()) detail += (detail.empty() ? "" : ": ") + a;
    std::string s = "exception " + code_hex(f.code);
    if (!detail.empty()) s += " (" + detail + ")";
    return s + " at " + where_text(f, w);
}

// The step text a runtime gives: one line, printable, at most 160 bytes ("" when blank).
inline std::string clean_step(const std::string& raw) {
    std::string s;
    for (const char c : raw) {
        const auto u = static_cast<unsigned char>(c);
        s += u < 0x20 || u == 0x7F ? ' ' : c;
    }
    // squeeze the runs of spaces that \r\n and the like left
    std::string out;
    for (const char c : s)
        if (!(c == ' ' && (out.empty() || out.back() == ' '))) out += c;
    while (!out.empty() && out.back() == ' ') out.pop_back();
    if (out.size() > 160) {
        out.resize(157);
        while (!out.empty() && (static_cast<unsigned char>(out.back()) & 0xC0) == 0x80) out.pop_back();  // whole UTF-8
        if (!out.empty() && static_cast<unsigned char>(out.back()) >= 0xC0) out.pop_back();
        out += "...";
    }
    return out;
}

// kiln.log, after "ShroudForge's runtime update failed: its Lua runtime stops (Kiln runs on): "
inline std::string explain(const Failure& f) {
    std::string s;
    if (f.call == Call::tick)
        s = "KfcRuntimeTick (ShroudForge's native runtime, kfc-runtime.dll) faulted: " + describe(f.fault, f.where);
    else if (f.how == How::fault)
        s = "shroudforge_update (ShroudForge's runtime, shroudforge-runtime.dll) faulted: " + describe(f.fault, f.where);
    else
        s = "shroudforge_update (ShroudForge's runtime, shroudforge-runtime.dll) returned false: the runtime caught a "
            "Rust panic in its update (a runtime that logs it says which on an [sf] line above)";
    if (!f.step.empty()) s += "; its update was in: " + f.step;
    char tail[96];
    std::snprintf(tail, sizeof tail, "; turn %llu, %.1f s after the runtime started", static_cast<unsigned long long>(f.turn),
                  f.seconds);
    return s + tail;
}

// shroudforge.json "reason" (the launcher shows it beside mode "failed")
inline std::string reason(const Failure& f) {
    std::string s = f.how == How::fault ? std::string(call_name(f.call)) + " faulted: " + describe(f.fault, f.where)
                                        : "shroudforge_update returned false (a Rust panic in ShroudForge's update: see "
                                          "ShroudForge's log)";
    if (!f.step.empty()) s += " (in: " + f.step + ")";
    return s;
}

}  // namespace ksf::update_failure
