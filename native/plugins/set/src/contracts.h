// SPDX-License-Identifier: MIT
// From Shrouded Engine Tweaks 0.2.0 runtime/contracts.h, Copyright (c) 2026 Cacaida, MIT
// (licenses/ShroudedEngineTweaks-LICENSE.txt). The catalog entries (patterns, anchors, fields, notes) are SET's
// reverse engineering, unchanged. Kiln's changes: an entry names the typed return-change link Kiln has for it
// (hk::AfterThunk); since 0.2.0-dev.32.15 the game builds an entry was checked on are build record data instead of a list
// of link stamps (the entry names the qualification its build records carry, docs/kiln/set.md "Game builds"), and since
// 0.2.0-dev.32.16 its function and anchors are sigdb names (sigdb/symbols/server.d/set.json holds SET's patterns and anchor
// bytes, unchanged, so sigport carries them with game updates) instead of patterns compiled in here; an anchor's live bytes
// must still be the file's (kiln.hooks code_state), as SET compared live memory with them.
// The interception catalog: game functions SET reverse-engineered itself, with everything a rule needs to know about
// each and what a rule may do to it. Pointer-field writes, blocking and return changes work only on these targets; a
// mod's own pattern gets observation and scalar argument rules (docs/architecture.md).
#pragma once
#include <cstdint>
#include <functional>
#include <string>
#include <string_view>
#include <vector>

#include "hooks.h"

namespace contracts {

enum Cap : uint8_t { Args = 1, Fields = 2, Block = 4, After = 8 };

// An instruction the RE found inside the function (the one reading a field, a call to a known callee), tying the entry to
// more than its prologue: a sigdb name scoped to the function's first bytes (set.json holds its bytes), which must
// resolve to exactly fn + offset (or fn + altOffset when a compiler layout shift moved the same instruction to a second
// verified offset), and whose `size` bytes must still be the exe file's in memory (as SET compared live memory with the
// anchor's bytes: a patch over them turns the entry off).
struct Anchor {
    uint32_t offset;
    uint32_t size;
    const char* symbol;
    uint32_t altOffset = 0;
};

// A field a rule may read and change, through the pointer in argument arg (0-based): its offset and kind (bool, i8..u64,
// f32, f64, entity) come from the RE, not from reflection. stack: the pointee is on the calling thread's stack, checked
// at every call. Otherwise the RE showed the calling thread owns it; an entry lists at most one such writable field, so
// no call changes more than one field another thread could see. readOnly: conditions only, never changed.
struct Field {
    uint8_t arg;
    const char* name;
    uint32_t offset;
    const char* kind;
    bool stack;
    bool readOnly = false;
};

struct Entry {
    const char* name;
    std::vector<const char*> args;  // every position, as Hooks.observe declares them (no reflected Type*)
    const char* ret;                // void, bool, i8..u64, f32, f64, or hidden (an aggregate returned through a pointer)
    uint8_t caps;
    std::vector<Field> fields;
    // Kiln: what the build record of a game build this entry was checked on qualifies ("qualified/set.<name>", answered by
    // KilnApi.feature): the entry is off on any other build, whatever its pattern finds (fail closed).
    const char* qualified;
    const char* symbol;             // the function's sigdb name (its pattern is set.json's)
    std::vector<Anchor> anchors;
    const char* note;  // from the RE: why each capability is safe on this function
    hk::AfterThunk thunk = hk::NoThunk;  // Kiln: the return-change link for an After entry (hooks.cpp)
};

const std::vector<Entry>& catalog();

struct Status {
    std::string name;
    uintptr_t fn = 0;        // 0 while off
    std::string why;         // empty when the entry checked out
    const Entry* entry = nullptr;
};

// Whether this game build's record qualifies `qualified` (an Entry's; plugin.cpp asks KilnApi.feature).
using Qualified = std::function<bool(const char* qualified)>;
// The address the core's sigdb resolved for a name on this build, 0 when it did not (plugin.cpp asks KilnApi.symbol).
using Resolve = std::function<uintptr_t(const char* symbol)>;
// Whether the live code in [at, at + size) is the exe file's bytes (plugin.cpp asks kiln.hooks code_state: hk::liveIsFile);
// false with err set when it cannot tell.
using Live = std::function<bool(uintptr_t at, size_t size, std::string& err)>;

// Every entry on this build: well formed, its qualification on this build's record, its sigdb name resolved, every
// anchor resolved at its offset with its live code the file's. A failing entry is off ("Untested build" when the record
// does not qualify it, "Pattern: ..." when its function did not resolve, "Anchor N differs", "Anchor N: <why the live
// code cannot be checked>"); the others are unaffected. anyBuild (after a game update) checks the names and anchors
// whatever the record says, to show which entry still matches the code before its build record is written.
std::vector<Status> check(const Resolve& resolve, const Live& live, const Qualified& qualified, const std::vector<Entry>& entries,
                          bool anyBuild = false);

// The startup check's result, for rules, the Status window and Features().
void setChecked(std::vector<Status> s);
std::vector<Status> checked();
bool find(std::string_view name, Status& out);

// What a rule on e works with: its argument declarations, and its fields as rule values.
std::vector<hk::Arg> args(const Entry& e);
rules::Loc loc(const Field& f);
rules::Loc retLoc(const Entry& e);  // the return kind; width 0 for void

}  // namespace contracts
