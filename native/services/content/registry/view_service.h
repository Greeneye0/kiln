// SPDX-License-Identifier: MIT
// kiln.content registry views: the service behind kiln.registry.view (native/core/abi/services/kiln_registry_view.h).
//
// One catalog per process (the game's types do not change while it runs), built at the first call after the stage (resources
// are resident from then on): every registry of the schema as a stable view, every struct type that has resources as an
// advanced one (views.h). Entries of an advanced view are listed from kiln.assets when first needed and again when the type's
// resources change (a mod's new resources); reads decode the resident bytes through the game's reflection under kiln.content's store
// lock (rbytes::member), so a read never sees a half-written slot. Stable views read through the registry (kiln.registry's
// resolved view), so what they give is what the registry gives, mapped and proven per build.
// Every refusal names the view, the entry and the field in Kiln words; kiln.log gets each distinct one once (at most 256).
// The game is reached only through the Env: the service and its host test have no game memory and no service table.
#pragma once
#include <filesystem>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <unordered_map>
#include <vector>

#include "../../../core/abi/kiln_api.h"
#include "model_bytes.h"
#include "services/kiln_assets.h"
#include "services/kiln_registry_view.h"
#include "views.h"

namespace kc::registry::views {

// Codex R3-03: what a read may still make (rbytes::Budget: bytes of compact JSON text, charged as the value is made; over it the read
// stops, sets over and returns false). The env's reads below take one; nullptr: unbounded (a single read).
// Codex R4-02/R4-04: a batch's answer is charged on its own text, the Kiln values as the conversion makes them (views.h kiln_value's
// budget); the env's reads get the decode guard (ServiceEnv::many_decode), never what the answer has left.
using Budget = rbytes::Budget;
// Codex R4-02: a list's elements handed over one at a time as they are read (column, elements): false stops the read.
using Each = rbytes::Each;

// Changed discards the tentative values and budgets. Ok and Failed commit the decoding budget.
enum class StreamResult { Ok, Failed, Changed };

struct ServiceEnv {
    // The game's resources are resident and the caller can enter views. Checked before taking a view lock.
    // False + *why when the call is unavailable.
    std::function<bool(std::string* why)> ready;
    // Every struct type of the game's reflection that has at least one resource: qualified name and hash.
    std::function<std::vector<std::pair<std::string, uint32_t>>(std::string* why)> resource_types;
    // One type, depth-limited (rbytes describe); nullopt: not a struct type of this build.
    std::function<std::optional<TypeDesc>(const std::string& type)> describe;
    // The resources of a type, in the archive's order (parts other than 0 left out).
    std::function<bool(uint32_t type_hash, std::vector<KilnAssetKey>* out)> list;
    // INT3: a cheap count of a type's resources (no copy) and the generation of what a listing names (the registry's): a view's
    // listing is taken again only when either moves. Unset: listed at every call, compared with the last listing (the world
    // index made ~110k reads over 12,269 templates, each listing every key)
    std::function<size_t(uint32_t type_hash)> count;
    std::function<uint64_t()> generation;
    // review of J1d (G3b): the highest part number + 1 of a type's resources (1: each resource is one part; a world scene's chunks
    // are parts), for the build's catalog file (views_check.py); unset: not named there
    std::function<uint32_t(uint32_t type_hash)> parts;
    // One member of a resource (path "" = the whole resource) as rbytes::member_typed gives it (each variant with its "$type");
    // false + *why. budget (Codex R3-03, member_object's, column's and elements' too): what decoding the value may make (a batch's
    // guard, ServiceEnv::many_decode); a value that would take more stops being made: false and budget->over. nullptr: unbounded.
    std::function<bool(const KilnAssetKey& key, const std::string& type, const std::string& path, json* out, std::string* why, Budget* budget)> member;
    // dev.32 J1d: the same, a struct the path names given as the object of its members with its "$type" (a variant's kind, a list's
    // element), never the one scalar it may hold (rbytes::member_typed object). Unset: member.
    std::function<bool(const KilnAssetKey& key, const std::string& type, const std::string& path, json* out, std::string* why, Budget* budget)>
        member_object;
    // fix-views-perf: one member of every element of a list (a column: "entities" and "templateIndex" give each entity's template
    // index, in the list's order; rest "" each element whole; "$type" each variant element's qualified type, null for an empty
    // one), as a read of the list whole gives each element's, without reading the elements' other members, one value per element.
    // rest is a dotted member path (no brackets). Codex R4-02: each value is handed to each as it is made (rbytes::column's
    // streaming read), never a list of them: false from each stops the read (Failed, *why ""). budget: the values' in all. Unset:
    // the list read whole through member and each element's member picked out of it.
    std::function<StreamResult(const KilnAssetKey& key, const std::string& type, const std::string& list, const std::string& rest, const Each& each,
                               std::string* why, Budget* budget)>
        column;
    // Codex R4-02: the member at path as member gives it, a list's elements handed to each one at a time as they are made (each as
    // the list read whole holds it): *listed true; a member that is no list (or that the read makes no list of) is *out, *listed
    // false (rbytes::elements). false from each stops the read (Failed, *why ""). Unset: member, the list then converted whole.
    std::function<StreamResult(const KilnAssetKey& key, const std::string& type, const std::string& path, const Each& each, json* out, bool* listed,
                               std::string* why, Budget* budget)>
        elements;
    // Codex R4-02: the kinds of value the member at path holds, by qualified type, from each variant's tag without making a value or a
    // name per element (rbytes::kinds): a list of variants each element's, one variant member its own; false + *why. The kind checks
    // of a batch's reads (a kind of the root's list of kinds an entry does not hold, a variant member that holds another) use it.
    // Unset: the column's "$type" (each type counted as it is read), else the list read whole.
    std::function<bool(const KilnAssetKey& key, const std::string& type, const std::string& path, std::unordered_map<std::string, uint32_t>* held,
                       std::string* why)>
        kinds;
    // The regmap of the running build (the registries' rows: coveredBy) and the alias table (regmap/views.json; missing: none).
    std::function<bool(map::RegMap* out)> regmap;
    std::function<bool(Aliases* out, std::vector<std::string>* errs)> aliases;
    std::optional<Schema> schema;  // unset: the generated one
    // Stable views: the registry's resolved view (kiln.registry read/select) and a field's mapping on this build. Codex R4-02: limit,
    // the bytes the value's text may take (what a batch's answer has left; SIZE_MAX: any): longer, KILN_ERR_BUFFER_TOO_SMALL with
    // nothing made (the registry measures the value before it writes its text).
    std::function<KilnResult(const std::string& registry, const std::string& id, const std::string& field, std::string* out, size_t limit)> registry_read;
    std::function<KilnResult(const std::string& registry, const std::string& selector, std::string* out)> registry_select;
    std::function<bool(const std::string& qualified, std::string* state, std::string* reason)> registry_mapping;
    std::function<void(int level, const std::string& line)> log;  // 0 info, 1 warn
    // Called once, at the first call after the stage: the registry prepares a deferred base on its worker now, so a stable view's
    // first read finds it ready (stage::Runner::warm; dev.32 J1b). Unset: nothing.
    std::function<void()> warm;
    // Called once, when the catalog is built: views_json of the catalog (Kiln names, type hashes, collisions; no entry counts).
    // kiln.content writes it per game build to its data folder for the maintainer's check (tools/registrygen/views_check.py;
    // dev.32 J1b), again when a Kiln update changes it (write_catalog_file). Unset: nothing.
    std::function<void(const json& catalog)> exported;
    // Codex R2-04: what the game's data is at now, for an answer a short buffer sends its caller back for (the table keeps it for the
    // retry): the registry's report number (a live edit, a world's registry load) and the session's world generation (a world
    // started or stopped). A kept answer serves the retry only while all three are what they were when it was made, and the views
    // are ready. Unset: the registry generation (ServiceEnv::generation) and no world.
    // Codex R3-04: and *live, the data as it is committed: the live registry's epoch (registry_live_epoch, sampled under
    // kiln.content's store lock that the bytes a read decodes are written under: one more at every composition the live back-end
    // lands, a Registry.Reauthor turn's install included, and at a world's begin and end). An applied change moves it as its bytes
    // are written, before the report that names it is published (the report number moves only then, and a stable view's values
    // with it).
    std::function<void(uint64_t* content, uint64_t* world, uint64_t* live)> revision;
    // Codex R2-03: read_many's bounds, checked while its answer is made (0: kiln_registry_view.h's, 65,536 entries, a selector's
    // too, 1,048,576 values (entries x fields), 64 MiB of answer); a test sets smaller ones. Codex R3-03: the bytes hold while each
    // value is made too. Codex R4-02/R4-04: charged on the answer's text, the Kiln values as the conversion makes them, each list
    // read one element at a time (a list that would go over stops at the element that does), a registry's value measured before
    // its text is made; exactly, so an answer of many_bytes is made byte for byte.
    size_t many_entries = 0, many_values = 0, many_bytes = 0;
    // Codex R4-04: the decode guard, what the env's reads may make of the game's form of one value of a batch (bytes of its text, as
    // rbytes::Budget counts it; 0: 64 MiB). The game's form (member names, "$type", GUID text) is never charged to the answer; a value
    // whose game form alone is more refuses the batch (KILN_ERR_INVALID_ARGUMENT, read it alone). A single read is not guarded.
    size_t many_decode = 0;
};

// Whether the running world's answer to a stable view's read (registry_live_read's code and text) is the view's answer; *rc becomes
// the view's code (an element the list does not have is UNAVAILABLE, never an unknown entry). false: the composed values answer: the
// world has not loaded the entry (they say whether the view has it), or it cannot read the field now and gives no reason.
bool live_answers(KilnResult* rc, const std::string& text);

class Service {
   public:
    explicit Service(ServiceEnv env);
    // kiln.registry.view's members. On a refusal (KILN_ERR_UNAVAILABLE, KILN_ERR_NOT_FOUND, KILN_ERR_INVALID_ARGUMENT) *out is
    // the reason in Kiln words; on KILN_OK it is the JSON the header describes. Any thread: the service lock is held only to
    // build the catalog (once) and to take or publish an entry listing, never while the game's bytes are read, so a long
    // listing of one view (thousands of entries: seconds) holds back no other call.
    KilnResult views(std::string* out);
    KilnResult fields(const std::string& view, std::string* out);
    KilnResult read(const std::string& view, const std::string& id, const std::string& field, std::string* out);
    KilnResult select(const std::string& view, const std::string& selector, std::string* out);
    KilnResult entry(const std::string& view, const std::string& id, std::string* out);
    // dev.32 J1d: the fields of one kind of a variant field ("components[lifeTime]"), derived when first asked and kept.
    KilnResult kind_fields(const std::string& view, const std::string& kind, std::string* out);
    // fix-views-perf: many fields of many entries in one call (kiln_registry_view.h read_many_json): request {"ids": [..] or a
    // selector, "fields": [..], "reasons"?}; the answer as the header describes. One preparation, one listing and one resolution of
    // each field for the whole call (the world index read ~110k fields one call each).
    KilnResult read_many(const std::string& view, const std::string& request, std::string* out);
    // review of J1d: builds the catalog now, on the calling thread (Kiln's worker at the end of a start with a view reader:
    // warm_catalog), so a first call from the tick finds it built; a call meanwhile waits for it (prepare holds the service lock),
    // and nothing is built twice. Not ready yet (before the stage): nothing, the first call builds it.
    void warm();
    // Codex R2-03: the table's note of a call that could not make its answer (kiln.log, once per reason); never throws.
    void failed(const char* what) noexcept;
    // Codex R2-04: what the game's data is at now (ServiceEnv::revision); false: the views are not ready (an answer the table kept
    // serves no retry then).
    // Codex R4-03: and declared, the declared registries' committed generation (declared::Host::revision): a mod's declared
    // registry changes under its own lock and calls its subscribers before the stage republishes, so the report number and the
    // live epoch let a subscriber's retry copy the answer made before the change.
    struct Stamp {
        uint64_t content = 0, world = 0, live = 0, declared = 0;  // Codex R3-04: live, ServiceEnv::revision's
        bool operator==(const Stamp&) const = default;
    };
    bool stamp(Stamp* out);

   private:
    // One listing of an advanced view's entries, never changed once published: a call keeps the one it started on (a later
    // listing replaces it in entries_, never in place).
    struct Entries {
        std::vector<KilnAssetKey> keys;  // the type's resources they were made from
        uint64_t generation = 0;         // ServiceEnv::generation when they were listed (INT3)
        std::vector<std::string> ids, names;
        std::vector<std::string> guids;  // each entry's resource GUID (the game's text): a "guid:" selector (review of J1d)
        // by id; by GUID the entry that names the resource (part 0, else its first part listed); fix-views-perf: a resource's other
        // parts in the view's order (a guid: selector looked at every entry: 12,269 string compares a select, the world index's GUID map
        // made one select per template)
        std::unordered_map<std::string, size_t> by_id, by_guid;
        std::unordered_map<std::string, std::vector<size_t>> other_parts;
    };
    using Listing = std::shared_ptr<const Entries>;
    // The other views' listings one call has taken (an id field resolves each view's GUIDs from one listing per call).
    using Taken = std::map<std::string, Listing>;
    // fix-views-perf: what one read of a field does for any entry of its view, resolved once and kept for the process (the catalog
    // and the kinds' catalogs never change once built): the row, the member path, the kind checks, how the value is read; a field no
    // entry can read (no such field, a malformed path, a kind the view cannot read) its refusal. The world index read each of 8
    // fields of 12,269 templates, each read resolving its path and copying the variant row's 687 kinds.
    struct Plan {
        KilnResult rc = KILN_OK;  // not KILN_OK: every entry is refused with `why`
        std::string why;
        std::string note;      // the kiln.log line of a refusal (once per field and kind of refusal)
        bool kind = false;     // a path through a kind of value ("components[lifeTime].lifeTime")
        bool object = false;   // read as the object of its members (member_object): a variant, a kind read whole
        bool whole = false;    // a kind read whole (its fields' object with "$kind")
        bool column = false;   // one member of every element of a list ("entities[].templateIndex")
        bool kinds = false;    // ... each element's kind of a list of variants ("components[].$kind": member "$type" of each)
        bool element = false;  // one element of a list by index ("rewardItems[2]")
        bool fill = false;     // a plan of a shape: `game` has "[]" where each path's own indices go (filled)
        ViewField one;         // the row as read (a list element by index: the element's kind)
        std::shared_ptr<const KindView> kv;  // kind: the kind's catalog the row is in
        std::string game;      // the member path (a column: the list's)
        std::string rest;      // a column: the member path below each element ("" the element itself)
        std::vector<TypeCheck> checks;  // single variant members on the way: the kind each must hold
        std::string generic;   // kind: the generic Kiln path (a refusal's text)
        // kind, in a list of kinds that is the root's member ("components[bossHealthBar].displayName"): that list's member path, the
        // kind's type and which of that kind (#k). A batch reads each entry's kinds once (one look at its components) and refuses a
        // kind the entry does not hold without walking to it.
        std::string presence, presence_type;
        uint32_t presence_nth = 0;
    };
    using PlanP = std::shared_ptr<const Plan>;
    PlanP plan_of(const View& v, const std::string& field);  // cached, a path with indices by its shape (at most kMaxPlans)
    Plan make_plan(const View& v, const std::string& field);
    KilnResult prepare(std::string* why);  // the catalog (under mu_); KILN_OK: catalog_ is built and never changes again
    Listing entries(const View& v, std::string* why);  // the current listing (listed again when the type's resources changed)
    KilnResult read_one(const View& v, const Listing& es, size_t i, const std::string& field, Taken* taken, json* out, std::string* why);
    // budget (Codex R3-03, R4-02): what the value's Kiln text may take of a batch's answer, charged as the conversion makes it (a list
    // read one element at a time); guard (R4-04): what its reads may decode. nullptr: unbounded. Over either, KILN_ERR_INVALID_ARGUMENT
    // and that budget's over.
    KilnResult read_plan(const View& v, const Plan& p, const std::string& field, const Listing& es, size_t i, Taken* taken, Conv* conv, json* out,
                         std::string* why, Budget* budget = nullptr, Budget* guard = nullptr);
    static std::string filled(const Plan& p, const std::string& field);
    static std::string no_value(const View& v, const Plan& p, const Listing& es, size_t i);  // a refusal of an entry without the value
    // the kinds the entry's list of kinds holds (by type, how many of each); false: they did not read (each kind then read as asked)
    bool kinds_held(const View& v, const Listing& es, size_t i, const std::string& list, std::unordered_map<std::string, uint32_t>* held);
    KilnResult find_entry(const View& v, const std::string& id, Listing* es, size_t* i, std::string* why);
    // the entries of one listing a selector names, in the view's order (guid: that resource's; nullptr: an id, a glob or a name)
    static std::vector<size_t> selected(const Entries& es, const std::string& selector, const std::string* guid);
    // limit (Codex R4-02): the bytes the value's text may take (ServiceEnv::registry_read's)
    KilnResult read_stable(const View& v, const std::string& id, const std::string& field, std::string* out, size_t limit = SIZE_MAX);
    void note(const std::string& line);
    std::string no_view(const std::string& view) const;  // the refusal of a name no view has
    // dev.32 J1d: a kind's catalog (derived once, kept for the process: the game's types do not change while it runs)
    std::shared_ptr<const KindView> kind_view(const View& v, const ViewField& variant, const Kind& k, std::string* why);
    // The field a generic Kiln path with a kind selector names: a kind catalog's field, or (*whole) the variant field and the
    // kind when the path ends at the selector, or (*element) a list's element ("...dataStorage[]").
    struct Found {
        const ViewField* field = nullptr;
        std::shared_ptr<const KindView> kv;  // the catalog the field is in (a whole kind: that kind's)
        const Kind* whole = nullptr;
        bool element = false;
    };
    KilnResult find_field(const View& v, const std::string& generic, Found* out, std::string* why);
    RefFn refs_of(Taken* taken);

    ServiceEnv env_;
    std::recursive_mutex mu_;
    bool built_ = false;
    bool warmed_ = false;  // env_.warm was called
    std::string unbuilt_;  // why the catalog has no advanced views (no type list on this build), "" when it has
    Catalog catalog_;
    Aliases aliases_;
    Schema schema_;          // dev.32 J1d: kept for the kinds' catalogs (which fields an edit can take)
    map::RegMap rm_;         // ... and the rows that cover them
    bool have_rm_ = false;
    std::map<std::string, std::shared_ptr<const KindView>> kinds_;  // "<view>|<kind prefix>"
    std::unordered_map<std::string, PlanP> plans_;                 // "<view>\n<field>", "<view>\1<shape>" (fix-views-perf)
    std::map<std::string, Listing> entries_;
    std::map<std::string, std::shared_ptr<std::mutex>> listing_;  // one listing of a view at a time
    std::set<std::string> noted_;
};

// The catalog file of a game build (<data>/content/registry/views-<side>-<exe sha256>.json, views_check.py's input; the
// exported env member's production half, view_table.cpp): written when it does not hold text yet (a first start of the build, a
// Kiln update that changes the catalog, a file left cut), through a temporary file renamed over it. true: the file holds text.
bool write_catalog_file(const std::filesystem::path& file, const std::string& text);

// The C table (kiln_registry_view.h) over a service: argument checks, the copies out (a refusal's reason too). Binds the one
// service the table serves (once, before it is registered; a later call replaces it).
const KilnRegistryViewApi* view_table(Service* service);

// Registers kiln.registry.view over the game (view_table.cpp; kiln-content.dll only). stage_service.cpp's bind_service calls it.
void bind_view_service();
// review of J1d: builds the bound service's catalog now, on the calling thread (stage_service.cpp posts it to Kiln's base worker
// through the stage's Env::warm_views at the end of a start with a view reader). Nothing before bind_view_service.
void warm_catalog();

// The game's reflection as views.h's plain types (view_types.cpp, over gamedata's type graph); nullopt: not a struct type.
std::optional<TypeDesc> describe_type(const std::string& qualified);

}  // namespace kc::registry::views
