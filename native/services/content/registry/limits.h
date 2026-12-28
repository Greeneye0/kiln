// SPDX-License-Identifier: MIT
// kiln.content registry stage: the limits registry's back-end (dev.32 registry-r3b; regmap/common/limits.json, entries kind
// hooks, backend hook). Limits the game's code holds as fixed numbers, not data: Kiln answers the game's own check with the
// registry's value through a hook of its own, installed only when the value is not the game's (no edit: no hook, nothing of
// the game's code touched).
//
// Each hook value has a name (a regmap row's path), the game's own value read from its code at start, and an answer:
//   altarCap   sigdb limits/AltarLimit: min(BalancingTable.altarsPerFlameLevel[level], 16), the 16 an immediate
//              (limits/altars.cap). Kiln's hook answers min(the level's table value, cap): at or below the game's 16 that is
//              min(the game's own answer, cap); above it Kiln reads the level's value as the game does (the registry's table
//              pointer at limits/altars.registry, the level list at limits/altars.table).
//   giftRange  sigdb limits/GiftRange: the gifting distance getter, `movss xmm0,[rip+d]; ret`, the squared distance (2500 =
//              50 m) the host's gift check and the players' UI compare with. Kiln's value is in metres; the hook answers its
//              square. The literal is shared with another reader, so the getter is hooked, never the literal.
//   uiTextureBytes  client startup only. The original instruction must still reserve 128 MiB before a change.
//   sceneViews  client startup only, and settled before the stage (scene_views.h): kiln.ui makes room for a second view of the
//              world before the game's own code runs. Here the stage's answer is only compared with it. The game's own is 0.
//   animatedBodyMemory, animatedBodies  room for a world's animated bodies (1.0): the values go to kiln.bodies, which grows the
//              stores of the worlds made later (kiln.build's body_store.cpp has the hook). The base is the game's own size of
//              this process's store (a server's world, a player's display) and its number of places.
// The values are restart fields: the stage composes them at start and apply() takes them for the process (a later entry point
// is RestartRequired, as for the boot back-end). Only altar and gift values are compared at join.
// The pure parts (the answers, the game's value in Kiln units) are host-tested; the code reads and the hooks come through Env.
#pragma once
#include <cstdint>
#include <functional>
#include <map>
#include <optional>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "stage.h"

namespace kc::registry::limits {

using json = nlohmann::json;

// The hook values, by the name a row's path gives (tools/registrygen/regmap_check.py HOOK_VALUES has the same list).
struct HookValue {
    const char* name;
    const char* kind;  // "int" or "float": the Kiln value
};
inline constexpr HookValue kValues[] = {{"altarCap", "int"}, {"giftRange", "float"}, {"uiTextureBytes", "int"},
                                        {"sceneViews", "int"}, {"animatedBodyMemory", "int"}, {"animatedBodies", "int"}};
bool known(const std::string& name);

// ---- the answers (pure) ----
// The altar limit the game's code gets: `original` is the game's own answer (min(value, game_cap)); `value` the level's table
// value read as the game reads it (nullopt: not readable). At or below game_cap: min(original, cap). Above it: min(value, cap),
// and the game's own answer when the value cannot be read (never more than the game allows by guesswork).
uint32_t altar_answer(uint32_t original, int64_t game_cap, int64_t cap, std::optional<uint32_t> value);
// Where the game's BalancingRegistry keeps its table pointer (sigdb limits/altars.registry since 0.2.0-dev.32.16: the disp8 of
// AltarLimit's `mov rax,[rcx+d8]`, 0x20 on every build so far): a positive, pointer-aligned one-byte displacement, or the
// altar value has another shape on this build.
inline bool registry_slot_ok(int64_t slot) { return slot > 0 && slot < 128 && slot % static_cast<int64_t>(sizeof(void*)) == 0; }
// The squared distance the gift getter gives for a range in metres (float, as the game keeps it).
float gift_answer(double metres);
// The game's gifting range in metres from the getter's literal (the squared distance); nullopt: not a usable distance.
std::optional<double> gift_range_of(float squared);

// ---- kiln-content.dll (or a host test's fakes) ----
struct Env {
    std::function<bool(const char* name, uintptr_t* out)> fn_address;  // function address via kiln.gate.functions
    std::function<bool(const char* name, int64_t* out)> constant;      // sigdb constant
    std::function<bool(uintptr_t addr, void* out, size_t n)> read;     // a guarded read of the game's memory
    // the exe file's bytes of the game's code at addr (kiln.hooks read_original): a hook another module put in before Kiln's
    // first read does not hide the game's own code; unset or false: the live bytes (read)
    std::function<bool(uintptr_t addr, void* out, size_t n)> read_code;
    // installs the hook of one value (its answer is read from answers() at each call); false + *why: not installed
    std::function<bool(const std::string& name, std::string* why)> install;
    std::function<bool(uint32_t* out, void* registry, uint32_t level)> call_altar;  // limits.altarLimit::call
    std::function<bool(float* out)> call_gift;                                       // limits.giftRange::call
    std::function<void(int level, const std::string& line)> log;       // 0 info, 1 warn, 2 error
    std::function<bool(uintptr_t immediate, uint32_t bytes)> patch_budget; // client boot only
    std::function<bool()> draws;  // this process has a renderer (a client); unset: it has none
    // kiln.bodies' ask with both values (0: the game's own); false + *why: that room is not to be had here
    std::function<bool(uint64_t bytes, uint32_t places, std::string* why)> ask_bodies;
    std::function<bool(const char* name)> feature;  // sigdb feature, "qualified/<name>" too
    bool client = false;                            // the game client: a player's display is the store of the base value
};
void bind(Env env);
void reset();  // host tests: forget the values, the answers and the hooks

// The game's own value of a hook value, from its code (model::set_hook_values). false + *why: not found on this build.
bool base_value(const std::string& name, json* out, std::string* why);
void explain_body_refusals(std::vector<Refusal>& refused);

// The answers the hooks give now (read by the hooks at each call, lock-free).
struct Answers {
    int64_t altar_cap = 0;     // 0: the game's own
    int64_t game_altar_cap = 0;
    int64_t altar_table = 0;   // limits/altars.table
    int64_t altar_registry = 0;  // limits/altars.registry (since 0.2.0-dev.32.16)
    float gift_squared = 0;
    bool gift_answers = false; // false: the game's own distance
};
Answers answers();

// The limits registry's restart fields (boothook::Hooks::hooks): each composed over the game's value and taken; a value that
// is not the game's installs its hook (once). One outcome per field; *notes for kiln.log. Returns how many values were taken.
size_t apply(const stage::BootResource& rb, std::vector<stage::BootOutcome>* outcomes, std::vector<std::string>* notes);

// registry.json / kilnctl status: per value the game's own, the value taken, and whether its hook is in.
json state();

// ---- the altar rule's two values (dev.32 api-shape) ----
// The game's altar check answers min(the world's Flame level's value of balance.altarsPerFlameLevel, a cap in its code): the
// table is the progression (how many altars at each Flame level), the cap (limits.maxAltars, the game's own 16) one ceiling over
// every level, and raising it is the explicit choice to go past the game's 16 with what that costs (altars past the 16th give
// build zones without the base features, the zones' network message counts them in one byte, a player's game draws at most 32
// zone borders). The two stay apart: a table edit, a relative one (add 5) included, never crosses 16 by itself. A table above
// the cap in effect is a mod that raised one and not the other: kiln.log says so, with what to raise.
// outcomes: a start's boot outcomes (the balance table's and limits' among them); game_cap: the game's own cap (0: unknown).
std::vector<std::string> altar_notes(const std::vector<stage::BootOutcome>& outcomes, int64_t game_cap);

// ---- the lab's proof (proof.cpp) ----
// One value set as an answer for a moment (the producer's probe: no registry layer), and taken back. The hook is installed
// for it when it is not in yet. false + *why: the hook cannot answer on this build.
bool probe_set(const std::string& name, double value, std::string* why);
void probe_clear(const std::string& name);
// What the game's code gets back from the hooked function now, in the value's Kiln unit (calls the game's function: the
// gift getter as it is, the altar limit over a scratch balancing table whose levels all hold `table_value`).
std::optional<double> game_answer(const std::string& name, uint32_t table_value, std::string* why);

// ---- another hook of the same game function (dev.32 review; coordinator decision: warn and report, never refuse) ----
// A mod or plugin may hook the function Kiln's hook of a value answers through (More Flame Altars' own AltarLimitHook detours
// the altar check). kiln.hooks keeps every link of one function in one chain, in order, and the first link that answers by
// itself decides what the game gets. Kiln keeps its hook and says so: one conflict line per other hook in registry.json and
// the Conflicts view (an older path: certain for a kiln.hooks link, best effort for another module's jump), and a warning in
// kiln.log.
struct OtherHook {
    std::string owner;    // the link's owner as kiln.hooks names it ("mod:more-flame-altars"), or a foreign jump's module
    bool before = false;  // it runs before Kiln's link
    bool foreign = false; // another module's jump at the function, not a kiln.hooks link (best effort)
};
// The other hooks of the function at `rva` (its offset in the exe) in kiln.hooks' hook map (map_json; state/hooks.json's
// shape: targets[] {rva, links[] {owner} in chain order, foreignBefore, foreignOver}). Kiln's own links are those whose owner
// contains `own` ("kiln-content"). Empty: no other hook, no such target, or not a hook map.
std::vector<OtherHook> other_hooks(const json& map, uint64_t rva, const std::string& own);
// The hook values Kiln's hooks answer with now (a registry value taken at start that is not the game's): name -> {value,
// the game's own}.
std::map<std::string, std::pair<double, double>> answering();
// The registry field of a hook value ("altarCap" -> "maxAltars").
std::string field_of_value(const std::string& name);
// The conflict lines of one hook value (`name`, answered with `value` where the game's own is `game`, set by `registry_mod`)
// with the other hooks of its function, one line each, in Kiln words (the field, the mods, never the game's function).
std::vector<Line> hook_lines(const std::string& name, const std::vector<OtherHook>& others, double value, double game,
                             const std::string& registry_mod);

// ---- what the hooks answer (kiln-content.dll's handlers call these on the game's threads; lock-free) ----
// The altar limit for the game's call (registry, level) whose own answer is `original`.
uint32_t altar_hook_answer(void* registry, uint32_t level, uint32_t original);
// The gift getter's answer while Kiln answers (true, *out: the squared distance); false: the game's own.
bool gift_hook_answer(float* out);
// The level's value of a balancing registry's altar table, read as the game reads it (guarded); nullopt: not readable.
std::optional<uint32_t> table_value_at(void* registry, uint32_t level);

}  // namespace kc::registry::limits
