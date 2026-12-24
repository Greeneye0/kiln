// SPDX-License-Identifier: MIT
// kiln.content registry stage: the plan cache (0.2.0-dev.32, P3x; BRIEF 4.4 "Plan cache").
//
// A start's plan is what composing its edits gave: the composed result (every field's chain, conflicts, refusals, entries
// added and removed), the older paths' rows below the registry, the save checks' refusals and where each boot field's entry
// lives. It is a function of what the composition read, and only of that:
//   - the composer: this cache's format, kComposeVersion, Kiln's version and build stamp, the model's decoder, the schema;
//   - the game build and the mapping: side, exe SHA-256, the regmap (common rows and the build's record);
//   - the game data: the base the stage read (the base cache's family, the digest of every resource it was decoded from and
//     the keys of every type it listed), with the archive-writer packages named on its entries, and the values of the hooks
//     registries (limits: read from the game's code, no resource; review-p3x);
//   - the mods' inputs: each mod in compose order with its version, every batch as IR (data sections, batches submitted
//     before the stage), the edits refused before the stage;
//   - each mod's generation (the Gate, DESIGN 3.3: a generation-1 mod's rows compose above every older mod's; G2);
//   - a GameStart stage callback's code and inputs: Kiln.Host's fingerprint of its folder's input files and its configuration
//     (the order row's "inputs", RegistryHost.InputsFingerprint), for a mod built for the Gate (G2, start speed);
//   - the older paths: the boot documents below the registry (their content and the front-end candidates).
// The stage keys a start by a SHA-256 over all of them; a start whose key has a kept plan takes it and composes nothing
// (stage.cpp). Any other input misses: no false hits. A start the cache cannot key soundly composes as before and says why
// (a rollback, effect replay, raw member edits, a stage callback without a fingerprint or of a build older than the Gate, old
// paths without an identity, plan-cache.off). A hit does not call a keyed stage callback: the plan holds the turns it made at
// the start that kept it, and they are the mod's edits again (the composition, the live back-end's batches, the start's plan).
// The entries live under kiln.content's data folder (plan-cache/<key>.json, never game files), each with a digest of its own
// text: a damaged or foreign entry is ignored and written again, never trusted. At most kKeep entries and kMaxBytes are kept
// (plan-cache/index.json, newest first).
// Plain data in and out: the stage gives the texts and the files; nothing here touches the game, a lock or a thread.
#pragma once
#include <cstdint>
#include <map>
#include <string>
#include <utility>
#include <vector>

#include "compose.h"

namespace kc::registry::plan_cache {

inline constexpr const char* kFormat = "kiln-plan-cache 1";
// Bumped whenever composition could give another result for the same inputs (compose.cpp, saves.cpp's judge of restart fields,
// the old paths' rows in boot_bridge.cpp): part of every key, next to Kiln's build stamp.
// 2: G6, an add gives its read-only definition fields (given_at_add); 3: dev.33 F, a game entry's own texts (Result::game_texts);
// 4: lore note texts: a later pass composes gameTexts over the ones before it (compose_after)
inline constexpr const char* kComposeVersion = "kiln-compose 4";
inline constexpr size_t kKeep = 8;                    // entries kept (newest first)
inline constexpr size_t kMaxBytes = size_t{64} << 20;  // bytes kept in all; one entry over half of it is not kept
inline constexpr const char* kDir = "plan-cache";
inline constexpr const char* kIndex = "plan-cache/index.json";
inline constexpr const char* kOff = "plan-cache.off";  // support and labs: while it is there, no start uses or keeps a plan

struct Plan {
    std::vector<OldWrite> old;         // the older paths' rows, as the stage resolved them over this base
    Result result;                     // composed, before the stage's own refusals (made outside compose) are added
    std::vector<Refusal> save_refused;  // the save checks' refusals of restart fields (saves.h)
    // a boot field's entry: "<registry>|<id>" -> its resource's key (stage.cpp key_text) and type
    std::map<std::string, std::pair<std::string, std::string>> places;
    // G4: an array entry's element in that resource's list (entries kind array), "<registry>|<id>" -> element; others have none
    std::map<std::string, int32_t> elements;
    // G2: the GameStart stage callbacks' turns, in the order they were made (mod, batch): a hit gives them back as those mods'
    // edits without calling the callbacks (only keyed callbacks reach a kept plan: stage.cpp plan_bypass)
    std::vector<std::pair<std::string, Batch>> turns;
    // G4 (review): the boot documents of mods built for the Gate, as their mods' edits (mod, batch), in the documents' order: a hit
    // places them in those mods' inputs as the composing start did (stage.cpp place_document_batch), never as callback turns
    std::vector<std::pair<std::string, Batch>> docs;
};

// The schema as a digest (a key part: every name, type, range and op of every field and its migrations).
std::string schema_digest(const Schema& schema);

json plan_json(const Plan& p);
// false + *why: not a plan this Kiln wrote (a member missing or of another type); *out is then unusable.
bool plan_in(const json& j, const Schema& schema, Plan* out, std::string* why);

// An entry's file under the data folder.
std::string file_of(const std::string& key);
// An entry's text: the key, the parts it was made from (kiln.log names what changed at a miss) and the plan, with a digest of
// the plan's text.
std::string entry_text(const std::string& key, const json& parts, const Plan& p);
// An entry back. false + *why: damaged (not JSON, the digest does not match), another key's, another format's, or not a plan.
bool read_entry(const std::string& text, const std::string& key, const Schema& schema, Plan* out, std::string* why);

// The kept entries, newest first: key, parts, bytes. A damaged index reads as empty.
struct Kept {
    std::string key;
    json parts;
    size_t bytes = 0;
};
std::vector<Kept> read_index(const std::string& text);
std::string index_text(const std::vector<Kept>& kept);
// After keeping `fresh`: the entries the folder keeps (fresh first, then the others newest first, up to kKeep and kMaxBytes) and
// the keys of the ones to remove. An entry over kMaxBytes / 2 is not kept at all (it is in gone).
void keep(std::vector<Kept> kept, const Kept& fresh, std::vector<Kept>* out, std::vector<std::string>* gone);
// What differs between this start's parts and the newest kept entry's, in Kiln words ("the mods' inputs", "the game data", ...);
// empty: no entry to compare with.
std::string what_differs(const json& now, const std::vector<Kept>& kept);

}  // namespace kc::registry::plan_cache
