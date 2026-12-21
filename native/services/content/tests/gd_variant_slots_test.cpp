// SPDX-License-Identifier: MIT
// Ability list slots over the real walker and pack slot resolver, not the live binder's fake.
#include "../gamedata_walk.cpp"
#include "../gamedata_packs.cpp"
#include "../registry/model_bytes.cpp"  // the registry views' reader (kiln.registry.view) over the same bytes
#include <array>
#include <chrono>
#include <future>
#include <stdexcept>

namespace kc {
StoreMutex mu;
StoreMutex& store_mutex() { return mu; }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
bool rd(uintptr_t p, void* out, size_t n) { if (!p) return false; std::memcpy(out, reinterpret_cast<void*>(p), n); return true; }
std::string lower(std::string s) { for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c))); return s; }
uint32_t fnv1a(const void* p, size_t n) { uint32_t h = 2166136261u; for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u; return h; }
std::string ref_text(const uint8_t[16]) { return "none"; }
std::string read_blob_string(uintptr_t) { return {}; }
bool clones_registry_known(const uint8_t[16]) { return false; }
void logf(int, const char*, ...) {}
bool guid_parse(const std::string&, uint8_t[16]) { return false; }
KilnContentValue decode(const Field& f, const uint8_t* b) {  // whole numbers (the views' reads of the costs' configs), else none
    KilnContentValue v{};
    if (f.vt != KILN_CV_INT || f.bytes > 8) return v;
    int64_t i = 0;
    std::memcpy(&i, b, f.bytes);
    v.type = f.vt, v.i = i, v.f = static_cast<double>(i);
    return v;
}
std::map<uintptr_t, std::array<uint8_t, 16>> originals;
bool store_original(uintptr_t p, uint8_t n, uint8_t* out) { const auto it = originals.find(p); if (it == originals.end()) return false; std::memcpy(out, it->second.data(), n); return true; }
bool store_below_registry(uintptr_t, uint8_t, uint8_t*) { return false; }  // attr-gear: no layers here (memory as it is)
// A pack's config add (pack_added_configs): Kiln's near memory is the arena past the resource; the store writes a layer at once and
// keeps what it replaced, as store_original gives it.
uint8_t* near_next = nullptr;
uint8_t* near_end = nullptr;
void* near_alloc(uintptr_t, size_t n) {
    n = (n + 15) & ~size_t(15);
    if (!near_next || n > static_cast<size_t>(near_end - near_next)) return nullptr;
    void* p = near_next;
    near_next += n;
    return std::memset(p, 0, n);
}
bool store_put(KilnOwner, uint64_t, uint32_t, uint32_t, int32_t, int32_t, uintptr_t addr, uint8_t n, const uint8_t* bytes, const std::string&) {
    if (!originals.count(addr)) std::memcpy(originals[addr].data(), reinterpret_cast<const void*>(addr), n);
    std::memcpy(reinterpret_cast<void*>(addr), bytes, n);
    return true;
}
bool store_drop(KilnOwner, uintptr_t) { return false; }
// a config add's layer on the list header, evaluated over what memory holds (no layer below here) and written at once, as store_put writes
bool store_put_eval_below(KilnOwner, uint64_t, uint32_t, uint32_t, int32_t, int32_t, uintptr_t addr, uint8_t n, LayerEval eval, const std::string&) {
    uint8_t below[16] = {}, out[16] = {};
    std::memcpy(below, reinterpret_cast<const void*>(addr), n);
    std::string why;
    if (!eval(below, n, out, &why)) return true;  // the layer holds the value below
    if (!originals.count(addr)) std::memcpy(originals[addr].data(), reinterpret_cast<const void*>(addr), n);
    std::memcpy(reinterpret_cast<void*>(addr), out, n);
    return true;
}
void store_set_gate(uintptr_t) {}
bool encode(const Field& f, const KilnContentValue& v, uint8_t* bytes, std::string*) {  // whole numbers only (the costs' Sint32 configs)
    const int64_t i = v.i;
    std::memcpy(bytes, &i, f.bytes);
    return true;
}
double as_double(const KilnContentValue& v) { return v.f; }
// parse_leaf's reference checks (add_config's value is a whole number, so none of these is reached)
const KilnApi* g_api = nullptr;
Registry no_items;
Registry& reg(uint32_t) { return no_items; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
const Field* Schema::find(const std::string&) const { return nullptr; }
std::string guid_text(const uint8_t[16]) { return {}; }
namespace gd {
std::map<uint32_t, const TType*> types;
GRegistry fixture_registry;
uintptr_t resource = 0;
uint64_t resource_size = 0;
GRegistry& greg(uint32_t) { return fixture_registry; }
const GEntry* GRegistry::get(uint32_t) const { return entries.empty() ? nullptr : &entries[0]; }
const GEntry* GRegistry::lookup(const std::string&) const { return nullptr; }
void buff_guid_note(const uint8_t[16]) {}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const { for (const auto& f : fields) if (f.name == n) return &f; return nullptr; }
const TType* type_hash(uint32_t h) { const auto it = types.find(h); return it == types.end() ? nullptr : it->second; }
const TType* type_named(const std::string& n) { for (const auto& [_, t] : types) if (t->name == n) return t; return nullptr; }
bool res_list(uint32_t, std::vector<std::array<uint8_t, 16>>*) { return false; }
uintptr_t res_data(const uint8_t[16], uint32_t, uint64_t* size) { if (size) *size = resource_size; return resource; }
bool valid_section(uint32_t s) { return s == KILN_GD_SEQUENCES; }
const char* section_name(uint32_t) { return "sequences"; }
}
}

namespace {
using namespace kc;
using namespace kc::gd;
int checks = 0;
void check(bool ok, const char* why) { ++checks; if (!ok) throw std::runtime_error(why); }
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
TType scalar, time_type, variant, array, configs, event, part, parts, sequence;
void setup() {
    scalar = {.name="keen::sint64", .size=8, .kind=K_S64};
    time_type = {.name="keen::Time", .size=8, .kind=K_STRUCT};
    time_type.fields = {{"value", rec(scalar), 0}};
    variant = {.name="variant", .size=12, .kind=K_BLOBVAR};
    array = {.name="variants", .size=8, .kind=K_BLOBARRAY, .inner_rec=rec(variant)};
    configs = {.name="keen::impact::Configurations", .size=16, .kind=K_STRUCT};
    configs.fields = {{"simple", rec(array), 0}, {"scaled", rec(array), 8}};
    event = {.name="keen::actor::PayUsageCost", .brief="PayUsageCost", .hash=1, .size=24, .kind=K_STRUCT};
    event.fields = {{"time", rec(time_type), 0}, {"impactValues", rec(configs), 8}};
    part = {.name="part", .size=8, .kind=K_STRUCT};
    part.fields = {{"events", rec(array), 0}};
    parts = {.name="parts", .size=8, .kind=K_BLOBARRAY, .inner_rec=rec(part)};
    sequence = {.name="keen::actor::ActorSequenceResource", .hash=2, .size=8, .kind=K_STRUCT};
    sequence.fields = {{"subSequences", rec(parts), 0}};
    types = {{1, &event}, {2, &sequence}};
    fixture_registry.type = &part, fixture_registry.available = true;
}
template<class T> void put(std::vector<uint8_t>& b, size_t at, T v) { std::memcpy(b.data() + at, &v, sizeof v); }
void cases() {
    setup();
    // resource: parts header +0, part/events header +8, two variant headers +16/+28, payloads +40/+64.
    std::vector<uint8_t> b(88);
    resource = reinterpret_cast<uintptr_t>(b.data()), resource_size = b.size();
    put<int32_t>(b, 0, 8), put<uint32_t>(b, 4, 1);
    put<int32_t>(b, 8, 8), put<uint32_t>(b, 12, 2);
    for (size_t i = 0; i < 2; ++i) {
        put<uint32_t>(b, 16 + i * 12, 1), put<int32_t>(b, 20 + i * 12, 20 + i * 12), put<uint32_t>(b, 24 + i * 12, 24);
        put<int64_t>(b, 40 + i * 24, i ? 900 : 650);
    }
    Entry e; e.id = 7, e.addr = resource;
    GEntry sub; sub.id = e.id, sub.addr = resource + 8; fixture_registry.entries = {sub};
    std::vector<std::vector<GdValueSlot>> slots;
    std::string why;
    auto walk = [&](std::vector<std::string> paths) { why.clear(); return gd_variant_slots(KILN_GD_SEQUENCES, e, "subSequences[0].events", event.name, paths, &slots, &why); };
    check(walk({"time", "impactValues.0xaf236ece"}), "normal slots and absent configs resolve");
    check(slots.size() == 2 && slots[0][1].absent && slots[1][1].absent, "absent configs are null slots");
    const int32_t field0 = slots[0][0].field, field1 = slots[1][0].field;
    std::array<uint8_t, 16> original{}; std::memcpy(original.data(), b.data() + 8, 8); originals[resource + 8] = original;
    put<int32_t>(b, 8, 20), put<uint32_t>(b, 12, 1); // patched header selects only the second event
    check(walk({"time"}) && slots.size() == 2 && slots[0][0].addr == resource + 40 && slots[1][0].addr == resource + 64, "original header preserves event identities");
    check(slots[0][0].field == field0 && slots[1][0].field == field1, "slot names stay stable after header replacement");
    originals.clear(); put<int32_t>(b, 8, 8), put<uint32_t>(b, 12, 2);
    put<uint32_t>(b, 36, 4);
    check(!walk({"time"}), "truncated advertised event payload refuses before exposing a leaf");
    put<uint32_t>(b, 36, 24);
    resource_size = 68; // the second event's time and config headers run past this resource
    check(!walk({"impactValues.0xaf236ece"}), "truncated resource refuses instead of reading absent config headers past its end");
    resource_size = 24; // first variant header itself is truncated
    check(!walk({"time"}), "truncated variant header refuses");
    resource_size = b.size();
    check(walk({"time"}) && slots[0][0].field == field0 && slots[1][0].field == field1, "slot names stay stable on reload");
}
// attr-gear: an item can hold one config id twice (27235125: wands' 0x63d242a0 two floats, gliders' 0x9c371827 two whole numbers, the
// unused health-over-time potions' 0xbbe4bf53 a whole and a float). The game's binder writes every config in order (simple, then
// scaled) into the program variable with its id, so the LAST copy is the one a program reads: the configs' JSON names it, the path
// resolves it and Kiln writes it, so the registry's kind of the key (read from this JSON) is the kind kiln.gamedata writes.
void duplicate_configs() {
    TType u32 = {.name="keen::uint32", .size=4, .kind=K_U32};
    TType s32 = {.name="keen::sint32", .size=4, .kind=K_S32};
    TType whole = {.name="keen::impact::Sint32ImpactConfig", .brief="Sint32ImpactConfig", .hash=11, .size=8, .kind=K_STRUCT};
    whole.fields = {{"configId", rec(u32), 0}, {"value", rec(s32), 4}};
    TType timed = {.name="keen::impact::TimeImpactConfig", .brief="TimeImpactConfig", .hash=12, .size=16, .kind=K_STRUCT};
    timed.fields = {{"configId", rec(u32), 0}, {"value", rec(time_type), 8}};
    types[11] = &whole, types[12] = &timed;
    // simple header +0 (two variants at +16), scaled header +8 (none); variant headers +16 (time) and +28 (whole); payloads +40, +56
    std::vector<uint8_t> b(64);
    resource = reinterpret_cast<uintptr_t>(b.data()), resource_size = b.size();
    put<int32_t>(b, 0, 16), put<uint32_t>(b, 4, 2);
    put<uint32_t>(b, 16, 12), put<int32_t>(b, 20, 20), put<uint32_t>(b, 24, 16);  // +20 + 20 = +40
    put<uint32_t>(b, 28, 11), put<int32_t>(b, 32, 24), put<uint32_t>(b, 36, 8);   // +32 + 24 = +56
    put<uint32_t>(b, 40, 0x63d242a0u), put<int64_t>(b, 48, 2500000000);
    put<uint32_t>(b, 56, 0x63d242a0u), put<int32_t>(b, 60, 7);
    const gjson j = node_json(Node{&configs, resource});
    check(j.is_object() && j.size() == 1 && j.begin().value().value("$config", "") == "Sint32ImpactConfig",
          ("a config id held twice reads as the last one (the one a program reads): " + j.dump()).c_str());
    std::vector<Resolved> rs;
    std::string err;
    check(resolve(Root::Plain, Node{&configs, resource}, j.begin().key(), &rs, &err, nullptr) && rs.size() == 1 && rs[0].config == resource + 56,
          "the path of the id resolves the same last config");
    // a copy in scaled comes after every simple one: the last of the id is there (the binder applies scaled after simple)
    b.resize(96);
    resource = reinterpret_cast<uintptr_t>(b.data()), resource_size = b.size();
    put<uint32_t>(b, 4, 1);                                                          // simple: the time config alone
    put<int32_t>(b, 8, 64 - 8), put<uint32_t>(b, 12, 1);                             // scaled header +8: one variant at +64
    put<uint32_t>(b, 64, 11), put<int32_t>(b, 68, 80 - 68), put<uint32_t>(b, 72, 8);  // the whole config's payload at +80
    put<uint32_t>(b, 80, 0x63d242a0u), put<int32_t>(b, 84, 9);
    const gjson j2 = node_json(Node{&configs, resource});
    rs.clear();
    check(j2.is_object() && j2.size() == 1 && j2.begin().value().value("$config", "") == "Sint32ImpactConfig" &&
              resolve(Root::Plain, Node{&configs, resource}, j2.begin().key(), &rs, &err, nullptr) && rs.size() == 1 && rs[0].config == resource + 80,
          ("an id in simple and in scaled: the scaled copy, last in the binder's order: " + j2.dump()).c_str());
    types.erase(11), types.erase(12);
}
// A pack's config add on an ability's event (a cost of a kind the event lacks, the lab's costs-lab pack on the glider's updraft):
// add_config gives the event's configs a new array in Kiln's near memory, the game's own config first, the added one after it, and
// the added config lives there too. The bounded walk of the events reads them both: before, it found neither (every cost of the
// event, the game's mana too, read null). Bytes the game's header points at that Kiln did not make stay out of reach.
void pack_added_configs() {
    setup();
    originals.clear();
    TType u32 = {.name="keen::uint32", .size=4, .kind=K_U32};
    TType s32 = {.name="keen::sint32", .size=4, .kind=K_S32};
    TType whole = {.name="keen::impact::Sint32ImpactConfig", .brief="Sint32ImpactConfig", .hash=11, .size=8, .kind=K_STRUCT};
    whole.fields = {{"configId", rec(u32), 0}, {"value", rec(s32), 4}};
    types[11] = &whole, types[3] = &configs;
    // the resource (80 bytes): parts header +0, the part's events header +8, one PayUsageCost variant +16 with its payload at +32
    // (time +32, impactValues +40: simple +40 with one variant at +56, scaled +48 none), the event's mana config at +72 (100).
    // Kiln's near memory: the arena from +256 on.
    std::vector<uint8_t> arena(2048);
    resource = reinterpret_cast<uintptr_t>(arena.data()), resource_size = 80;
    near_next = arena.data() + 256, near_end = arena.data() + 768;
    put<int32_t>(arena, 0, 8), put<uint32_t>(arena, 4, 1);
    put<int32_t>(arena, 8, 8), put<uint32_t>(arena, 12, 1);
    put<uint32_t>(arena, 16, 1), put<int32_t>(arena, 20, 12), put<uint32_t>(arena, 24, 24);
    put<int32_t>(arena, 40, 16), put<uint32_t>(arena, 44, 1);
    put<uint32_t>(arena, 56, 11), put<int32_t>(arena, 60, 12), put<uint32_t>(arena, 64, 8);
    put<uint32_t>(arena, 72, 0xaf236eceu), put<int32_t>(arena, 76, 100);
    Entry e; e.id = 7, e.addr = resource;
    GEntry ge; ge.id = 7, ge.name = "Movement_Tool_HangGlider_Updraft_Skill", ge.addr = resource;
    fixture_registry.entries = {};
    std::vector<std::vector<GdValueSlot>> slots;
    std::string why;
    auto walk = [&] {
        why.clear();
        return gd_variant_slots(KILN_GD_SEQUENCES, e, "subSequences[0].events", event.name, {"impactValues.0xaf236ece", "impactValues.0x727d7f78"}, &slots, &why);
    };
    auto value = [](const GdValueSlot& s) { int32_t v = 0; std::memcpy(&v, reinterpret_cast<const void*>(s.addr), 4); return v; };
    check(walk() && slots.size() == 1 && !slots[0][0].absent && slots[0][1].absent && value(slots[0][0]) == 100,
          "the game's data: the event's own mana, no stamina");
    // the pack: stamina 11 on the event (the exemplar is an item's stamina cost, 46)
    g_ex_scanned = true;
    Exemplar ex;
    ex.hash = 11, ex.size = 8, ex.bytes.assign(8, 0);
    const uint32_t stamina = 0x727d7f78u;
    const int32_t item_value = 46;
    std::memcpy(ex.bytes.data(), &stamina, 4), std::memcpy(ex.bytes.data() + 4, &item_value, 4);
    g_ex[stamina] = ex;
    std::vector<Resolved> rs;
    std::string err;
    check(resolve(Root::Plain, Node{&event, resource + 32}, "impactValues.0x727d7f78", &rs, &err, nullptr) && rs.size() == 1 && !rs[0].node.t &&
              rs[0].add_configs == resource + 40,
          "a cost the event lacks resolves as a config to add");
    check(add_config(5, 1, KILN_GD_SEQUENCES, ge, rs[0], gjson(11), "costs-lab/content/costs-lab.json", &err), ("the pack adds it: " + err).c_str());
    int32_t rel = 0;
    std::memcpy(&rel, arena.data() + 40, 4);
    const uintptr_t moved = resource + 40 + static_cast<intptr_t>(rel);
    check(moved >= reinterpret_cast<uintptr_t>(arena.data() + 256) && moved < reinterpret_cast<uintptr_t>(near_end) && originals.count(resource + 40),
          "the event's configs now sit in Kiln's near memory, past the resource");
    check(walk() && slots.size() == 1, ("the walk still reads the event: " + why).c_str());
    check(!slots[0][0].absent && slots[0][0].addr == resource + 76 && value(slots[0][0]) == 100,
          "the event keeps its own mana, read where the game has it, after a pack added another cost");
    check(!slots[0][1].absent && value(slots[0][1]) == 11, "the pack's stamina reads as the pack set it");
    // the registry views' reader (kiln.registry.view: model_bytes.cpp over a resource's span)
    const std::string simple = "subSequences[0].events[keen::actor::PayUsageCost#0].impactValues.simple";
    auto view_of = [&](uintptr_t at, kc::rbytes::Node* root) {
        std::string vwhy;
        check(kc::rbytes::root(reinterpret_cast<const void*>(at), static_cast<size_t>(resource_size), sequence.name, root, &vwhy),
              ("a view's root: " + vwhy).c_str());
    };
    // another resource (+1024, the same layout) whose configs header points at this one's moved array: Kiln made those blocks
    // for this resource's header, so neither the walk of the other one nor a view of it reads them
    {
        const uintptr_t other = resource + 1024;
        std::memcpy(arena.data() + 1024, arena.data(), 80);
        put<int32_t>(arena, 1024 + 40, static_cast<int32_t>(static_cast<intptr_t>(moved) - static_cast<intptr_t>(other + 40)));
        Entry e2 = e;
        e2.addr = other;
        const uintptr_t mine = resource;
        resource = other;
        why.clear();
        check(gd_variant_slots(KILN_GD_SEQUENCES, e2, "subSequences[0].events", event.name, {"impactValues.0xaf236ece", "impactValues.0x727d7f78"}, &slots, &why) &&
                  slots.size() == 1 && slots[0][0].absent && slots[0][1].absent,
              ("another resource's walk reads none of the blocks made for this one's header: " + why).c_str());
        kc::rbytes::Node root;
        view_of(other, &root);
        std::string vwhy;
        std::unordered_map<std::string, uint32_t> held;
        check(!kc::rbytes::kinds(root, simple, &held, &vwhy) && vwhy.find("outside the resource") != std::string::npos,
              ("nor a view of it: " + vwhy).c_str());
        resource = mine;
    }
    // the registry views read the array the game reads too: the game's mana and the pack's stamina. Before, the moved list was
    // "outside the resource"
    {
        kc::rbytes::Node root;
        view_of(resource, &root);
        std::string vwhy;
        std::unordered_map<std::string, uint32_t> held;
        check(kc::rbytes::kinds(root, simple, &held, &vwhy) && held.size() == 1 && held["keen::impact::Sint32ImpactConfig"] == 2,
              ("a view's kinds of the event's configs after the pack's add: the game's and the pack's: " + vwhy).c_str());
        nlohmann::json j;
        check(kc::rbytes::column(root, simple, "value", &j, &vwhy) && j == nlohmann::json::parse("[100, 11]"),
              ("a view's column of the event's configs after the pack's add: " + j.dump() + " " + vwhy).c_str());
        check(kc::rbytes::member_typed(root, simple, &j, &vwhy) && j.is_array() && j.size() == 2 && j[0].value("value", 0) == 100 &&
                  j[1].value("value", 0) == 11,
              ("a view's read of the event's configs after the pack's add: " + j.dump()).c_str());
    }
    // a header the store did not write, pointing at an array Kiln did not make: out of reach, as any byte past the resource
    std::memcpy(arena.data() + 800, arena.data() + (moved - resource), 24);
    for (int i = 0; i < 2; ++i) {  // the copy's variants point where the original's do
        int32_t r = 0;
        std::memcpy(&r, arena.data() + (moved - resource) + i * 12 + 4, 4);
        r += static_cast<int32_t>((moved - resource) - 800);
        std::memcpy(arena.data() + 800 + i * 12 + 4, &r, 4);
    }
    put<int32_t>(arena, 40, 800 - 40);
    check(walk() && slots.size() == 1 && slots[0][0].absent && slots[0][1].absent,
          "configs in memory Kiln did not make read as none (the walk's bounds hold)");
    near_next = near_end = nullptr;
    g_ex.erase(stamina);
    types.erase(11), types.erase(3);
    resource = 0, resource_size = 0;
}
// Before any config add (an unmodded world), a read that falls outside its resource is refused as before without taking the
// blocks' lock: here a writer holds it, and the answer must not wait for it. Runs first, while no block is noted
void no_blocks_no_lock() {
    check(g_added_bytes.empty(), "no config add has run yet");
    std::unique_lock held(g_added_bytes_mu);
    auto asked = std::async(std::launch::async, [] { return config_add_bytes(0x10000, 0x100, 0x20000, 8); });
    const bool waited = asked.wait_for(std::chrono::seconds(2)) != std::future_status::ready;
    held.unlock();
    check(!asked.get(), "with no block, nothing outside the resource is Kiln's");
    check(!waited, "before any config add, a read outside the resource takes no lock (an unmodded world reads as before)");
}
// The real config_add_bytes at a block's edges (addresses only: it reads no memory). A range runs to a block's last byte and no
// further, an adjacent block made for the same header does not extend it, and the header lies whole inside the span asked about
void config_add_edges() {
    const uintptr_t res = 0x10000, block = 0x20000;
    note_added_bytes(block, 24, res + 0x40);       // two variants' array, for a configs header in a 0x100-byte resource
    note_added_bytes(block + 24, 16, res + 0x40);  // the next block, adjacent, for the same header
    note_added_bytes(block + 64, 16, res + 0xfc);  // a header whose 8 bytes run past that resource's end
    check(config_add_bytes(res, 0x100, block, 24), "a whole block");
    check(config_add_bytes(res, 0x100, block + 23, 1), "a block's last byte");
    check(config_add_bytes(res, 0x100, block + 24, 16), "the adjacent block, whole");
    check(!config_add_bytes(res, 0x100, block + 16, 16), "a range across two adjacent blocks is in no one block");
    check(!config_add_bytes(res, 0x100, block, 25), "one byte past a block's end");
    check(!config_add_bytes(res, 0x100, block - 1, 1), "a byte before the first block");
    check(!config_add_bytes(res, 0x100, block + 40, 1), "a byte past the second of two adjacent blocks");
    check(!config_add_bytes(res, 0x100, block + 64, 16), "a block whose header runs past the resource's end");
    check(config_add_bytes(res, 0x104, block + 64, 16), "the same block where the resource holds that header whole");
    check(!config_add_bytes(res + 0x41, 0x100, block, 24), "a resource that starts past the header");
    check(!config_add_bytes(res, 0x40, block, 24), "a resource that ends where the header starts");
    check(config_add_bytes(res + 0x40, 8, block, 24), "a span that is the header alone");
}
}
int main() {
    try {
        no_blocks_no_lock();
        config_add_edges();
        cases(); duplicate_configs(); pack_added_configs(); std::printf("gd-variant-slots-test: %d checks passed\n", checks); return 0; }
    catch (const std::exception& e) { std::printf("gd-variant-slots-test: FAIL: %s\n", e.what()); return 1; }
}
