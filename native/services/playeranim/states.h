// SPDX-License-Identifier: MIT
// kiln.playeranim, portable part: a mod's player-state definitions, <mod>/assets/player-states.json format 1, read as
// tools/animcook/anicook/playerstates.py reads them, verdict for verdict and word for word:
//   { "format": 1, "states": { "<name>": { "clip": ..., "like": ..., "blendIn": s, "loop": b, "speed": x } } }
// a pose ("kind": "pose") may have "blend": { "input": ..., "clips": { "<value>": clip or { "blend": ... } } } instead of its clip.
// Strict JSON as Python's json.loads takes it (no comments, no trailing commas, no NaN, no byte order mark), a key
// twice and an unknown key are errors. A wrong state is refused with its reason; the others stay. Whether `like` may
// be a neighbour and whether the clip is served is the merge's (merge.h). No Windows, no game, no Kiln API.
#pragma once
#include <cstdint>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "nlohmann/json.hpp"
#include "clip_part.h"

namespace kpa {

constexpr int kFormat = 1;
constexpr const char* kFileName = "player-states.json";
constexpr size_t kNameMax = 64;  // code points
constexpr double kSyncFade = 0.1f;     // a longer blendIn on a pose with "sync" is said; without the key it has no fade
constexpr double kBlendMax = 5.0;      // known to work; longer blends warn, never refuse
constexpr double kSmoothing = 0.2;     // playerstates.SMOOTHING, BLEND_DEPTH, POSE_NUMBERS
constexpr int kBlendDepth = 4;         // known to work (the game's own graphs go 3 deep); deeper warns, up to kBlendDepthMost
// A blend N deep stacks N + 1 poses in the 131,072 bytes a creature gets for them, and the game writes on past the end without a check. The
// player's graph is one for every mod and runs on the server too: of its 26 poses a blend 8 deep takes up to 19 in SM_Main and 23 in the
// deepest machine, two nested machines above it counted (playerstates.BLEND_DEPTH_MOST has the sum).
constexpr int kBlendDepthMost = 8;
constexpr size_t kPoseNumbers = 2;
// How deep the reader nests JSON (objects and arrays) before it refuses "too deeply nested": its parser recurses once per level,
// as do copies, comparisons and dumps of nlohmann::json. CPython raises RecursionError somewhere deeper; a fault here would
// end the game.
constexpr int kMaxJsonDepth = 512;

// The file as a whole cannot be read: no state of it loads.
struct DefinitionError : std::runtime_error {
    using std::runtime_error::runtime_error;
};

// Test seams (tests replace the id rules to make ids collide, as the Python tests do with mock).
struct IdHooks {
    uint32_t (*state_id)(const std::string& guid) = nullptr;           // FNV-1a-32 of the GUID's bytes
    uint32_t (*node_id)(const std::vector<std::string>& parts) = nullptr;  // FNV-1a-32 of "kiln.player.<parts>"
};

// UUIDv5 of "<mod>:<kind>:<name>" in Kiln.Blocks' namespace, as text (graphgen.derive, BlockIds.Derive).
std::string derive(const std::string& mod, const std::string& kind, const std::string& name);
// FNV-1a-32 of a GUID text's 16 bytes in the game's order (kfc.animgraph.fnv_guid); 0 when it is no GUID.
uint32_t fnv_guid_text(std::string_view guid);
// A clip of this mod's cook by name, or a GUID written out (8-4-4-4-12, any case; lower case returned).
std::string clip_guid(const std::string& mod, const std::string& clip);
// The id of a number of the mod's own in an animation graph (playerstates.number_id).
uint32_t number_id(const std::string& mod, const std::string& name);
// The id of the number that says when a state placed by the clock began, from the state's own id (graphgen.start_id), and of the one its
// clip reads: the seconds since then (graphgen.progress_id).
uint32_t start_id(uint32_t state);
uint32_t progress_id(uint32_t state);
// Why a mod's player states cannot load at all, or nullopt: the manifest must state "side": "both" and "clients": "mod".
std::optional<std::string> manifest_reason(const std::string& mod, const std::optional<std::string>& side, const std::optional<std::string>& clients);

// Clips, or blends again, by the value of one number (playerstates.Blend); the items by rising value.
struct Blend {
    struct Item {
        double value = 0;                    // a float32
        std::string ref, clip;               // the clip as written, and its GUID
        std::shared_ptr<const Blend> blend;  // else this
    };
    std::string name;     // the number, as written
    uint32_t number = 0;  // its id in the graph
    bool own = false;     // of the mod, not one of the game's
    double smoothing = 0;
    bool circular = false;
    std::vector<Item> items;
};

// One definition. `status` is empty while nothing has refused it, "refused" with `reason` after, "live" once merged.
struct State {
    std::string mod, name;
    std::string guid;  // derive(mod, "state", name)
    uint32_t id = 0;   // its FNV-1a-32
    std::optional<std::string> clip_ref, clip, like;
    std::optional<double> blend_in, speed;  // float32 values
    std::optional<bool> loop;
    std::shared_ptr<const Blend> blend;  // instead of the clip: a pose only
    bool pose = false;
    bool timed = false;  // a pose placed by the server's clock: it plays once, or loops from a start the server sets
    bool sync = false;   // a pose that begins as far through its clip as the pose before it was through its own
    bool villagers = false;  // asked for in the villagers' graph too
    bool from_boot = false;  // a mod may also supply states in its file
    ClipPart part{};         // only for a timed pose from code, bounded by the served clip at boot
    bool merge_unavailable = false;  // the merge failed before this state could go live
    std::optional<std::string> kind, machine, status, reason;
    std::vector<std::string> warnings;
    std::string log_as;  // the log's: states refused with the same share a line; empty: the reason itself (refusal_lines)

    // Record a warning once per state.
    void warn(const std::string& text);
    // Refuse with `why` (the text after "mod <mod>, state <name>: "). The first reason stays.
    void refuse(const std::string& why);
    void mark_unavailable(const std::string& why);
    // (reference, GUID) of every clip it plays, a blend's by rising value.
    std::vector<std::pair<std::string, std::string>> clips() const;
    // Its blend and those in it, from the outside in, by rising value.
    std::vector<const Blend*> blends() const;
    // (name, id) of the numbers of the mod's own it reads, each once, in the order a server fills them.
    std::vector<std::pair<std::string, uint32_t>> numbers() const;
    // The report's line: mod, name, guid, id, kind, like, machine, status, reason, "numbers" when it has any, "start" when it is timed,
    // "sync" when it begins in the stride, "villagers" when it is asked for in the villagers' graph.
    nlohmann::ordered_json entry() const;
};

// The log's lines for the refused states, in the states' order: those refused for one and the same thing share a line (how many, of
// which mods, the first few), any other keeps its reason. Every state keeps its own reason in the report and for the mod that asks.
std::vector<std::string> refusal_lines(const std::vector<State>& states);

struct ModStates {
    std::string mod;
    std::optional<std::string> side, clients;  // as the manifest writes them (nullopt: not written, or not a string)
    std::string source = kFileName;
    std::vector<State> states;
};

// The text of a player-states.json of mod `mod`. Throws DefinitionError when the file cannot be read at all.
ModStates parse(std::string_view text, const std::string& mod, const std::optional<std::string>& side, const std::optional<std::string>& clients,
                const std::string& source = kFileName, const IdHooks* hooks = nullptr);
// The file's bytes: not UTF-8 or a byte order mark is a DefinitionError (playerstates.load), then parse().
ModStates load_bytes(std::string_view bytes, const std::string& mod, const std::optional<std::string>& side, const std::optional<std::string>& clients,
                     const std::string& file_name = kFileName, const IdHooks* hooks = nullptr);

// re.sub(r"^\s*//.*$", "", text, flags=re.M): a line whose first non-space characters are // goes, with the white space
// before it (playergraph.ClipFacts' assets.json).
std::string strip_line_comments(std::string_view text);

// kiln.mod.json's bytes as the cooks read them (kfc/modjson.py: UTF-8 with or without a byte order mark, bad bytes as U+FFFD,
// // and /* */ comments and trailing commas outside quotes removed, then JSON):
// its "id", "side" and "clients" (nullopt when absent or not a string). Throws DefinitionError("<where>: <why>").
struct ManifestFields {
    std::optional<std::string> id, side, clients;
};
ManifestFields read_manifest_text(std::string_view text, const std::string& where);

// ---- mods that go or change after the boot merge ----

// One look at <game>/kiln/state/mods.json (schema/state-mods.schema.json), which Kiln.Host rewrites after every resolve, load,
// unload and reload. `generation` grows with every write in one process. A mod's `loadIndex` is its place among the loaded mods
// (null when not loaded): an unload takes a mod out of that list and a load appends it, so a reload moves the mod behind every
// mod that was after it, and a mod's loadIndex also drops when a mod before it goes.
struct ModsLook {
    bool ok = false;
    uint64_t generation = 0;
    std::map<std::string, std::string> state;  // id -> "loaded", "unloaded", "pending", ...
    std::vector<std::string> order;            // the ids with a loadIndex, by loadIndex
};
// ok false: not a mods.json of this process (broken, another pid when `pid` is not 0).
ModsLook read_mods_state(std::string_view text, uint64_t pid);
// What happened between two looks to the mods in `watched` (those with player states), one line each, in id order:
//   loaded, then not:           "mod X is <state> now: its player states stay ..."
//   not loaded, then loaded:    "mod X is loaded again: ..."  (not after "pending": that is the boot's own load)
//   loaded both times, but moved behind a mod that was after it: "mod X was reloaded: ..."
// A reload of the last loaded mod between two looks moves nothing and gets no line. Nothing when `before` is no look.
std::vector<std::string> mods_changes(const ModsLook& before, const ModsLook& after, const std::set<std::string>& watched);

// ---- the JSON reader, exposed for the tests ----

// A value as Python's json.loads(..., object_pairs_hook=list) gives it: objects keep their pairs in order, repeats
// included. Strings are WTF-8 (a \ud800 escape is a lone surrogate, as in a Python str).
struct Json {
    enum T : uint8_t { Null, True, False, Int, Float, Str, Arr, Obj } t = Null;
    std::string s;      // Str: the text; Int: the digits as written
    double f = 0;       // Float; Int: its value rounded to a double
    bool big = false;   // Int: too large for a double (float() raises OverflowError)
    std::vector<Json> items;        // Arr items, Obj values
    std::vector<std::string> keys;  // Obj keys
    const Json* find(std::string_view key) const;  // the last pair of that key, as dict() keeps it
};
// Python's json.loads. `strict_constants`: NaN, Infinity and -Infinity raise DefinitionError("<where>: <name> is not
// JSON") as playerstates' parse_constant does; otherwise they are numbers. A syntax error throws
// DefinitionError("<where>: <prefix><Python's message>").
Json parse_json(std::string_view text, const std::string& where, bool strict_constants, const std::string& prefix);
// Python's repr() of a JSON value as playerstates' parse leaves it (an object is its list of pairs).
std::string py_repr(const Json& v);

}  // namespace kpa
