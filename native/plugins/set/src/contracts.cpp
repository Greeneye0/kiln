// SPDX-License-Identifier: MIT
// gate: binder hooks (SET's rule catalog: the targets hooks.cpp's rules may change, found by sigdb name; the writes are hooks.cpp's)
// From Shrouded Engine Tweaks 0.2.0 runtime/contracts.cpp, Copyright (c) 2026 Cacaida, MIT
// (licenses/ShroudedEngineTweaks-LICENSE.txt). The catalog patterns, anchors, fields and notes are SET's reverse
// engineering. The game builds an entry was checked on are build record data (since 0.2.0-dev.32.15; before, link stamps
// here): "qualified" set.combat_xp / set.hit in sigdb/builds/<side>/<exe sha256>.json (docs/kiln/set.md "Game builds").
// Kiln qualifies combat_xp on its dedicated-server builds after a unique scan and a headless in-process probe of its
// field/block/return rules on that build (docs/kiln/set.md "Lab tests": tests/lab/combat_xp_static.py, then
// kiln-set-labprobe + setxplab); hit is also qualified statically on current client/server builds (27410447, 27410843)
// where its third anchor shifted +0x30 from +0x94f to +0x97f after the HitEvent copy unrolled with movups.
// Kiln's changes: an entry names the typed return-change link Kiln has for it
// (hk::AfterThunk), and since 0.2.0-dev.32.16 its function and anchors are sigdb names (sigdb/symbols/server.d/set.json
// holds SET's patterns and anchor bytes, unchanged; tests/set_catalog_sigdb_test.py checks every build finds what the
// compiled-in patterns found), each anchor's live code still compared with the file's through kiln.hooks (hk::liveIsFile).
#include "contracts.h"

#include <algorithm>
#include <cstring>
#include <mutex>
#include <utility>

#include "hooks.h"

namespace {

std::mutex gMx;
std::vector<contracts::Status> gChecked;

bool knownRet(std::string_view r) {
    for (const char* k : {"void", "bool", "i8", "i16", "i32", "i64", "u8", "u16", "u32", "u64", "f32", "f64", "hidden"})
        if (r == k) return true;
    return false;
}

bool kindKnown(const char* name, hk::Kind& k) { return name && hk::kindOf(name, k); }

std::string badField(const contracts::Entry& e, size_t i) {
    const auto& f = e.fields[i];
    hk::Kind k;
    rules::Loc l;
    if (f.arg >= e.args.size() || !f.name || !*f.name) return "field on an undeclared argument";
    if (!kindKnown(f.kind, k) || !hk::argLoc({k, {}}, f.arg, l)) return "field kind isn't a number";
    if (f.offset > 4096) return "field offset past 4096";
    for (size_t j = 0; j < i; ++j) {
        const auto& g = e.fields[j];
        if (g.arg == f.arg && (!strcmp(g.name, f.name) || (g.offset < f.offset + l.width && f.offset < g.offset + contracts::loc(g).width)))
            return "fields overlap or share a name";
    }
    return {};
}

// Empty if the entry itself is consistent.
std::string malformed(const contracts::Entry& e) {
    using namespace contracts;
    if (!e.name || !*e.name) return "no name";
    if (e.args.size() > 8) return "more than eight argument positions";
    hk::Kind k;
    for (const char* a : e.args)
        if (!kindKnown(a, k)) return "unknown argument kind";
    if (!e.ret || !knownRet(e.ret)) return "unknown return kind";
    if (!e.caps || e.caps > (Args | Fields | Block | After)) return "no or unknown capabilities";
    if ((e.caps & (Block | After)) && std::string_view(e.ret) == "hidden") return "hidden return can't be blocked or changed";
    if ((e.caps & After) && std::string_view(e.ret) == "void") return "a void return can't be changed";
    bool writable = std::any_of(e.fields.begin(), e.fields.end(), [](const Field& f) { return !f.readOnly; });
    if (bool(e.caps & Fields) != writable) return "fields capability and writable fields disagree";
    if (e.fields.size() > rules::kMaxWrites) return "more than eight fields";
    int shared = 0;
    for (size_t i = 0; i < e.fields.size(); ++i) {
        if (auto why = badField(e, i); !why.empty()) return why;
        shared += !e.fields[i].stack && !e.fields[i].readOnly;
    }
    if (shared > 1) return "more than one field off the stack";
    if (!e.note || !*e.note) return "no RE note";
    if (!e.symbol || !*e.symbol) return "no sigdb name";
    for (const auto& a : e.anchors) {
        if (!a.symbol || !*a.symbol) return "an anchor without a sigdb name";
        if (!a.size) return "an anchor without bytes";
    }
    return {};
}

// Empty if e's function and anchors resolved on this build, each anchor at its offset and its live code the exe file's;
// fn gets the function. The core's sigdb found each name once in the file (an anchor within its function's first
// bytes), so "not resolved" covers what the old pattern check called not found or ambiguous; the live check is the old
// comparison of memory with the anchor's bytes (those bytes are the file's at that address once sigdb put the anchor
// there).
std::string locate(const contracts::Resolve& resolve, const contracts::Live& live, const contracts::Entry& e, uintptr_t& fn) {
    fn = resolve ? resolve(e.symbol) : 0;
    if (!fn) return std::string("Pattern: sigdb has no ") + e.symbol + " on this game build";
    for (size_t i = 0; i < e.anchors.size(); ++i) {
        const auto& a = e.anchors[i];
        std::string err;
        const uintptr_t got = resolve(a.symbol);
        const uintptr_t want = (a.altOffset && got == fn + a.altOffset) ? fn + a.altOffset : fn + a.offset;
        const bool same = got == want;
        if (same && !live) err = "the live code cannot be checked";
        if (!same || !live || !live(want, a.size, err)) {
            fn = 0;
            return "Anchor " + std::to_string(i + 1) + (err.empty() ? std::string(" differs") : ": " + err);
        }
    }
    return {};
}

contracts::Status checkEntry(const contracts::Resolve& resolve, const contracts::Live& live,
                             const contracts::Qualified& qualified, const contracts::Entry& e, bool anyBuild) {
    contracts::Status s{e.name ? e.name : "", 0, malformed(e), &e};
    if (!s.why.empty()) return s;
    // this build's record qualifies the entry (no qualification, or no answer: off)
    if (!anyBuild && !(e.qualified && *e.qualified && qualified && qualified(e.qualified))) {
        s.why = "Untested build";
        return s;
    }
    s.why = locate(resolve, live, e, s.fn);
    return s;
}

}  // namespace

// Each entry comes with the RE that verified it (docs/architecture.md, Interception rules).
const std::vector<contracts::Entry>& contracts::catalog() {
    // Names and anchors are sigdb's (set.json); the anchors' offsets are the RE's. Anchors: the two reads of argument 2, and
    // the last ret. Server builds (Kiln's records): 26430253 (RVA 0x937270), 27054986 (RVA 0x948570; the same code: only
    // its three rip-relative constants moved, and they load the same 1.0, 0.5, 0.5; one direct caller, the same call
    // site), 27094742 (RVA 0x948b00; 27054986's code moved the same way, tests/lab/combat_xp_static.py).
    static const std::vector<Anchor> xpAnchors = {
        {0x14, 4, "set/CombatXp.is_set"}, {0x1A, 2, "set/CombatXp.level"}, {0xEC, 2, "set/CombatXp.ret"}};
    // Anchors: the healthChange read, the HitEvent post (hash, size) and healthChange copied into it (+0x94F on
    // 26430625/26430253, +0x97F on 27054636+/27054986+ after the HitEvent copy unrolled with movups).
    static const std::vector<Anchor> hitAnchors = {
        {0x3E7, 7, "set/Hit.health_read"}, {0x861, 11, "set/Hit.event_post"}, {0x94F, 6, "set/Hit.health_copy", 0x97F}};
    static const std::vector<Entry> entries = {
        // Levels and player count are u32: the function zero-extends them into a 64-bit convert, so a negative
        // level reads as about 4.29 billion and hits the XP cap. u32 rules stop at 0 instead. The return is u32 too:
        // the function returns rax, but the caller keeps eax and stores it as a dword, so 64-bit values would wrap.
        {"combat_xp", {"u32", "skip", "f32", "u32", "skip"}, "u32", Args | Fields | Block | After,
         {{1, "level", 0, "u32", true}, {1, "isSet", 4, "bool", true}},
         "qualified/set.combat_xp", "set/CombatXp", xpAnchors,
         "combat XP for one player and one kill: (player level, the victim's optional level, the victim's "
         "ExperienceSource.xpMod, players sharing, context). Leaf without calls, locks or writes. Its only caller (combat_experience_source) passes "
         "argument 2 as a slot in its own frame, rewritten before every call and not read after it. Block: nothing "
         "else happens inside it, and the caller only adds the returned eax to the player's XP and posts it in an "
         "XPGainedEvent. After: a leaf that makes no calls, so nothing in it reads its return address or walks the "
         "stack, and the deeper stack can't matter.",
         hk::ThunkCombatXp},
        {"hit", {"skip", "skip", "skip", "skip"}, "void", Fields,
         {{3, "healthChange", 0xBC, "i32", true},
          {3, "targetId", 0x94, "entity", true, true},
          {3, "rootTargetId", 0xA0, "entity", true, true},
          {3, "sourceId", 0xA4, "entity", true, true},
          {3, "rootSourceId", 0x90, "entity", true, true}},
         "qualified/set.hit", "set/Hit", hitAnchors,
         "one hit landing: (out flag, the target's attributes, the impact context, the pending hit). Its only caller, "
         "impact_hit_conclusion, passes argument 4 as a copy in its own frame (lea r9, [rbp+240h] at all three call "
         "sites), laid out like a HitEvent. healthChange is read once, added to the target's health attribute and "
         "only then copied into the HitEvent it posts, so a change reaches both. The entity ids are read-only: the "
         "caller looked the target up before the call, and nothing shows what changing them would do."},
    };
    return entries;
}

std::vector<contracts::Status> contracts::check(const Resolve& resolve, const Live& live, const Qualified& qualified, const std::vector<Entry>& entries,
                                               bool anyBuild) {
    std::vector<Status> out;
    for (const auto& e : entries) out.push_back(checkEntry(resolve, live, qualified, e, anyBuild));
    return out;
}

void contracts::setChecked(std::vector<Status> s) {
    std::lock_guard lock(gMx);
    gChecked = std::move(s);
}

std::vector<contracts::Status> contracts::checked() {
    std::lock_guard lock(gMx);
    return gChecked;
}

std::vector<hk::Arg> contracts::args(const Entry& e) {
    std::vector<hk::Arg> out(e.args.size());
    for (size_t i = 0; i < e.args.size(); ++i) hk::kindOf(e.args[i], out[i].kind);
    return out;
}

rules::Loc contracts::loc(const Field& f) {
    hk::Kind k = hk::Skip;
    rules::Loc l;
    hk::kindOf(f.kind, k);
    hk::argLoc({k, {}}, f.arg, l);
    l.field = true;
    l.offset = f.offset;
    l.stack = f.stack;
    return l;
}

rules::Loc contracts::retLoc(const Entry& e) {
    hk::Kind k = hk::Skip;
    rules::Loc l{0, 0};
    if (std::string_view(e.ret) != "void" && hk::kindOf(e.ret, k)) hk::argLoc({k, {}}, 0, l);
    return l;
}

bool contracts::find(std::string_view name, Status& out) {
    std::lock_guard lock(gMx);
    for (const auto& s : gChecked)
        if (s.name == name) { out = s; return true; }
    return false;
}
