// SPDX-License-Identifier: MIT
// Compile the real manifest reader and ownership decision on the host; discard unused game-memory paths at link time.
#include "../refs.cpp"
#include "../held_warning.h"
#include "moved_lists.h"  // an item's visual models list in near memory, noted for its header
#include <array>
#include <cstdarg>
#include <map>
#include <chrono>
#include <stdexcept>

namespace kc {
const KilnApi* g_api = nullptr;
std::string test_mods_dir;
std::vector<std::string> test_warnings;
std::string mods_dir() { return test_mods_dir; }
void logf(int, const char* fmt, ...) {
    char text[2048];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(text, sizeof text, fmt, args);
    va_end(args);
    test_warnings.emplace_back(text);
}
std::string lower(std::string s) {
    for (char& c : s) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    return s;
}
// What resolve() reaches on the host: no game memory (rd refuses), no assets service, no schema fields.
uint32_t fnv1a(const void* data, size_t n) { uint32_t h=2166136261u; for(size_t i=0;i<n;++i)h=(h^static_cast<const uint8_t*>(data)[i])*16777619u; return h; }
bool rd(uintptr_t, void*, size_t) { return false; }
// Kiln's near memory for visualModels' list (visual_models_noted)
alignas(16) uint8_t test_near[1024];
size_t test_near_used = 0;
void* near_alloc(uintptr_t, size_t n) {
    if (n > sizeof test_near - test_near_used) return nullptr;
    void* p = test_near + test_near_used;
    test_near_used += (n + 15) & ~size_t(15);
    return p;
}
const KilnAssetsApi* test_assets = nullptr;  // null: no assets service (every test but served_impact_programs)
const KilnAssetsApi* assets_api() { return test_assets; }
// The fields a case gives the item schema (perk_references); empty: none, as the other cases expect.
std::vector<Field> test_fields;
const Field* Schema::find(const std::string& path) const {
    for (const Field& f : test_fields)
        if (f.path == path) return &f;
    return nullptr;
}
#if KC_GAMEDATA
// kiln.gamedata's side (gamedata_clones.cpp) for perk_references: the perk clones a mod defined, by GUID and by clone name.
std::map<std::string, std::array<uint8_t, 16>> test_perk_clones;  // clone name ("<mod>.<block>") -> GUID
bool gd_template_defined(const uint8_t[16]) { return false; }
bool gd_perk_defined(const uint8_t guid[16]) {
    for (const auto& [n, g] : test_perk_clones)
        if (std::memcmp(g.data(), guid, 16) == 0) return true;
    return false;
}
bool gd_perk_named(const std::string& name, const std::string& mod, uint8_t out[16]) {
    std::string key = name;
    if (const size_t c = key.find(':'); c != std::string::npos && c > 0) key[c] = '.';
    for (const std::string& k : {mod.empty() ? std::string() : mod + "." + key, key})  // own mod's block first, as gamedata_clones.cpp
        if (auto it = test_perk_clones.find(k); it != test_perk_clones.end()) {
            std::memcpy(out, it->second.data(), 16);
            return true;
        }
    return false;
}
#endif
std::string guid_text(const uint8_t g[16]) {
    char b[37];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5], g[4],
                  g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
// Host fixture GUID decoder (same Windows byte layout as game.cpp; no game memory involved).
bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned a, b, c, d[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x", &a, &b, &c,
        &d[0], &d[1], &d[2], &d[3], &d[4], &d[5], &d[6], &d[7]) != 11) return false;
    const uint32_t aa = a;
    const uint16_t bb = b, cc = c;
    std::memcpy(out, &aa, 4);
    std::memcpy(out + 4, &bb, 2);
    std::memcpy(out + 6, &cc, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(d[i]);
    return true;
}
}

namespace {
int checks = 0;
void check(bool yes, const char* name) {
    if (!yes) throw std::runtime_error(name);
    ++checks;
}
KilnWorldTablesApi tables{};
std::string pool_status;
void table_references() {
    using namespace kc;
    KilnApi api{};api.service=[](KilnStr name,uint32_t)->const void* {
        return std::string(name.ptr,name.len)==KILN_WORLDTABLES_SERVICE?&tables:nullptr;
    };g_api=&api;
    tables.header={144,1};tables.state=[]()->int32_t{return KILN_WT_MERGED;};
    tables.material_id=[](const uint8_t*)->int32_t{return 213;};
    tables.status_json=[](char* out,size_t capacity,size_t* count)->KilnResult {
        *count=pool_status.size();if(!out || capacity<=*count)return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(out,pool_status.c_str(),pool_status.size()+1);return KILN_OK;
    };
    uint8_t guid[16];guid_parse("11111111-2222-4333-8444-555555555555",guid);
    pool_status=R"({"state":"merged","customPools":[{"guid":"11111111-2222-4333-8444-555555555555"}],"shapeBindings":[{"item":"22222222-2222-4222-8222-222222222222","pool":"11111111-2222-4333-8444-555555555555"}]})";
    uint8_t shape[16];guid_parse("22222222-2222-4222-8222-222222222222",shape);
    check(world_material(guid),"old worldtables prefix still admits material references");
    check(world_pool(guid,shape),"served custom pool admits its 16-byte GUID for the shape bound to it");
    guid[0]^=1;check(!world_pool(guid,shape),"unknown pool GUID is refused");guid[0]^=1;
    tables.header.size=offsetof(KilnWorldTablesApi,status_json);check(!world_pool(guid,shape),"short table never calls status_json");
    tables.header.size=144;pool_status=R"({"state":"off","customPools":[{"guid":"11111111-2222-4333-8444-555555555555"}]})";
    check(!world_pool(guid,shape),"off tables cannot authorize pool references");
    pool_status=R"({"state":"merged","customPools":[{"guid":42}]})";check(!world_pool(guid,shape),"malformed snapshot refuses without throwing");
    tables.status_json=nullptr;check(!world_pool(guid,shape),"missing member refuses without a null call");
    tables.header.size=offsetof(KilnWorldTablesApi,material_id);check(!world_material(guid),"short material table refuses before call");
    g_api=nullptr;
}
// Item 11: a mod's pool GUID on an item's equipment.voxelBlueprintMaterialPool only for the shape worldtables bound to it
// (its own mod's or a dependency's pool, roof agreeing; and that binding is in the handshake hash): not for a vanilla shape,
// another mod's item, or a roof shape on a wall pool.
void pool_references_need_their_binding() {
    using namespace kc;
    KilnApi api{};api.service=[](KilnStr name,uint32_t)->const void* {
        return std::string(name.ptr,name.len)==KILN_WORLDTABLES_SERVICE?&tables:nullptr;
    };g_api=&api;
    tables.header={sizeof(KilnWorldTablesApi),1};tables.state=[]()->int32_t{return KILN_WT_MERGED;};
    tables.status_json=[](char* out,size_t capacity,size_t* count)->KilnResult {
        *count=pool_status.size();if(!out || capacity<=*count)return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(out,pool_status.c_str(),pool_status.size()+1);return KILN_OK;
    };
    pool_status=R"({"state":"merged","customPools":[{"guid":"11111111-2222-4333-8444-555555555555"}],)"
                R"("shapeBindings":[{"item":"22222222-2222-4222-8222-222222222222","pool":"11111111-2222-4333-8444-555555555555"}]})";
    Schema s;Field f;f.path="equipment.voxelBlueprintMaterialPool";f.type_name="keen::ObjectReference<keen::VoxelBlueprintMaterialPool>";f.bytes=16;
    Pools p;uint8_t out[16];std::string why;
    const ItemFind none=[](const std::string&)->uintptr_t{return 0;};
    check(!resolve(s,f,"11111111-2222-4333-8444-555555555555",none,p,out,nullptr,nullptr,&why),"a served pool outside a shape bound to it is refused");
    check(why.find("material pool")!=std::string::npos && why.find("bound")!=std::string::npos,"and the refusal says it is a mod's pool the item is not bound to");
    uint8_t shape[16],other[16];guid_parse("22222222-2222-4222-8222-222222222222",shape);guid_parse("33333333-3333-4333-8333-333333333333",other);
    set_kitbash_item(shape);
    check(resolve(s,f,"11111111-2222-4333-8444-555555555555",none,p,out,nullptr,nullptr,&why),"the shape bound to the pool takes it");
    set_kitbash_item(other);
    check(!resolve(s,f,"11111111-2222-4333-8444-555555555555",none,p,out,nullptr,nullptr,&why),"another item (a vanilla shape, another mod's) does not");
    uint8_t pool[16];guid_parse("11111111-2222-4333-8444-555555555555",pool);
    p.by_type[f.type_name].insert(gof(pool)); // a previous bound shape now uses it in the loaded item registry
    check(!resolve(s,f,"11111111-2222-4333-8444-555555555555",none,p,out,nullptr,nullptr,&why),"a loaded shape's pool cannot bypass another item's binding check");
    set_kitbash_item(shape);
    check(resolve(s,f,"11111111-2222-4333-8444-555555555555",none,p,out,nullptr,nullptr,&why),"a cached pool still works on its bound shape");
    set_kitbash_item(nullptr);
    check(!resolve(s,f,"11111111-2222-4333-8444-555555555555",none,p,out,nullptr,nullptr,&why),"a cached pool cannot be assigned by a game-item rule");
    g_api=nullptr;
}
void malformed_entries() {
    using namespace kc;
    for (const char* key : {"kind", "type", "guid"}) {
        for (const json& bad : {json(nullptr), json(42), json(false), json::array(), json::object()}) {
            json entry = {{"name", "bad-model"}, {"kind", "resource"}, {"type", "keen::RenderModel"}, {"guid", "11111111-2222-4333-8444-555555555555"}};
            entry[key] = bad;
            std::unordered_set<G, GH> models;
            const size_t before = test_warnings.size();
            try { declared_models(json{{"entries", json::array({entry})}}, &models); }
            catch (const json::exception& e) { throw std::runtime_error(std::string("malformed ") + key + " threw: " + e.what()); }
            check(models.empty(), "malformed entry must not declare a model");
            check(test_warnings.size() == before + 1, "malformed entry must be logged once");
            check(test_warnings.back().find("bad-model") != std::string::npos, "warning must name the entry");
            check(test_warnings.back().find(key) != std::string::npos, "warning must name the invalid field");
        }
    }
}

void own_mod_models(const std::filesystem::path& root) {
    using namespace kc;
    check(!fs::exists(root), "fixture directory must be new");
    struct Fixture {
        fs::path path;
        ~Fixture() {
            set_kitbash_mod(nullptr);
            g_mod_folders.clear();
            g_decls.clear();
            std::error_code ec;
            fs::remove_all(path, ec);
        }
    } fixture{root};
    test_mods_dir = root.string();
    const std::string own = "11111111-2222-4333-8444-555555555555";
    const std::string other_type = "21111111-2222-4333-8444-555555555555";
    const std::string other_kind = "31111111-2222-4333-8444-555555555555";
    const std::string foreign = "41111111-2222-4333-8444-555555555555";
    const std::string unloaded = "51111111-2222-4333-8444-555555555555";
    const std::string unknown = "61111111-2222-4333-8444-555555555555";
    json manifest = {{"entries", json::array({
        json{{"kind", "resource"}, {"type", "keen::RenderModel"}, {"guid", own}},
        json{{"kind", "resource"}, {"type", "keen::JointAnimation"}, {"guid", other_type}},
        json{{"kind", "texture"}, {"type", "keen::RenderModel"}, {"guid", other_kind}},
        json{{"name", "bad-guid"}, {"kind", "resource"}, {"type", "keen::RenderModel"}, {"guid", nullptr}}
    })}};
    auto write_mod = [&](const std::string& id, const json& assets) {
        const auto folder = root / id;
        fs::create_directories(folder / "assets");
        std::ofstream(folder / "kiln.mod.json") << json{{"id", id}};
        std::ofstream(folder / "assets/assets.json") << assets;
    };
    write_mod("owner", manifest);
    write_mod("other", json{{"entries", json::array({json{{"kind", "resource"}, {"type", "keen::RenderModel"}, {"guid", foreign}}})}});
    write_mod("unloaded", json{{"entries", json::array({json{{"kind", "resource"}, {"type", "keen::RenderModel"}, {"guid", unloaded}}})}});
    std::ofstream(root / "unloaded/.disabled");
    KilnApi api{};
    api.service = [](KilnStr, uint32_t) -> const void* { return nullptr; };
    g_api = &api;

    std::unordered_set<G, GH> models;
    const size_t before = test_warnings.size();
    declared_models(read_jsonc(root / "owner/assets/assets.json"), &models);
    check(models.size() == 1, "only resource RenderModel entries declare models");
    check(test_warnings.size() == before + 1, "non-string GUID is skipped and logged once");
    auto accepted = [&](const std::string& text) {
        uint8_t g[16];
        check(guid_parse(text, g), "fixture GUID must parse");
        return declared_by_own_mod(g);
    };
    check(!accepted(own), "pack rules without a mod cannot use declared models");
    const std::string owner = "owner";
    set_kitbash_mod(&owner);
    check(accepted(own), "the item's own mod's declared model is accepted");
    check(!accepted(other_type), "another resource type is refused");
    check(!accepted(other_kind), "another entry kind is refused");
    check(!accepted(foreign), "a model only another loaded mod declares is refused");
    check(!accepted(unloaded), "a model only a disabled mod declares is refused");
    check(!accepted(unknown), "an unknown GUID is refused");
    const size_t cached_warnings = test_warnings.size();
    check(accepted(own), "the cached manifest still accepts its model");
    check(test_warnings.size() == cached_warnings, "cached malformed entry is not logged again");
    const std::string missing_mod = "unloaded";
    set_kitbash_mod(&missing_mod);
    check(!accepted(unloaded), "a disabled mod's folder cannot authorize its model");
    set_kitbash_mod(&owner);
    const auto mf = root / "owner/assets/assets.json";
    const auto stamp = fs::last_write_time(mf);
    std::ofstream(mf) << json{{"entries", json::array()}};
    fs::last_write_time(mf, stamp + std::chrono::seconds(1));
    check(!accepted(own), "hot reload removes a model declaration from the cache");

    // review of Codex R5-06: a kiln.mod.json saved as UTF-16 LE with its BOM (PowerShell 5's `>` and Out-File), JSONC, is
    // the mod Kiln.Host loads (File.ReadAllText): its folder is found by that id, as the registry's discovery finds it
    const std::string wide_guid = "71111111-2222-4333-8444-555555555555";
    {
        const auto folder = root / "wide-folder";
        fs::create_directories(folder / "assets");
        const std::string text = "{\"id\": \"wide\", \"name\": \"Wide\", // saved by a shell\n \"version\": \"1.0.0\",}";
        std::string bytes = "\xff\xfe";
        for (char c : text) bytes += c, bytes += '\0';
        std::ofstream(folder / "kiln.mod.json", std::ios::binary) << bytes;
        std::ofstream(folder / "assets/assets.json")
            << json{{"entries", json::array({json{{"kind", "resource"}, {"type", "keen::RenderModel"}, {"guid", wide_guid}}})}};
    }
    const std::string wide = "wide";
    set_kitbash_mod(&wide);
    check(accepted(wide_guid), "a UTF-16 kiln.mod.json with its BOM names its mod's folder (its declared model is accepted)");
    g_api = nullptr;
}
}

// A gem's equipment.program (keen::ImpactProgramReference) names a program a mod serves through kiln.assets as a
// keen::ImpactProgram (gem wave G2: the Kiln gem trigger programs): asset_served asks kiln.assets for that type.
uint32_t asked_type = 0;
void served_impact_programs() {
    using namespace kc;
    static KilnAssetsApi a{};
    a.header.size = sizeof a;
    a.resource_read = [](const KilnAssetKey* k, void*, size_t, size_t* n) -> KilnResult {
        asked_type = k->type;
        *n = 64;
        return k->type == 0xd4922d88u && k->guid[0] == 0x6e ? KILN_ERR_BUFFER_TOO_SMALL : KILN_ERR_NOT_FOUND;
    };
    test_assets = &a;
    uint8_t g[16] = {0x6e, 0x6c, 0x69, 0x6b};
    check(asset_served("keen::ImpactProgramReference", g), "an ImpactProgramReference to a served keen::ImpactProgram is loaded");
    check(asked_type == 0xd4922d88u, "ImpactProgramReference asks kiln.assets for keen::ImpactProgram (0xd4922d88)");
    g[0] = 0x11;
    check(!asset_served("keen::ImpactProgramReference", g), "an ImpactProgramReference nobody serves is not loaded");
    check(asset_served("keen::ObjectReference<keen::ImpactProgram>", (const uint8_t[16]){0x6e}), "ObjectReference<ImpactProgram> as before");
    test_assets = nullptr;
}

// Gem wave integration: a removed mod's trigger gem. Its "[Missing: ...]" placeholder keeps the recorded references;
// its equipment.program names a Kiln trigger program (or a program its mod cooked) that nothing serves once the mod is
// gone. Kept as the base's value, the placeholder ran the base gem's program (a Frostbite acted as a Gem of Bleeding).
// A placeholder names no program instead (the game's gem spawner runs nothing for a gem without a program), while every
// other unresolved reference keeps the base's value as before, and a program that does resolve is kept.
// kiln#130: a terrain brush's equipment.terrainVoxelObject names the keen::VoxelModelResource kiln.worldtables serves
// under the brush's item GUID (isTerrain set), as all 11 game items with that field name theirs. It was asked for as a
// keen::TerrainVoxelObjectDefinition resource, which the game data never cooks, so every terrain brush was refused.
void served_terrain_models() {
    using namespace kc;
    static KilnAssetsApi a{};
    a.header.size = sizeof a;
    a.resource_read = [](const KilnAssetKey* k, void*, size_t, size_t* n) -> KilnResult {
        asked_type = k->type;
        *n = 96;
        return k->type == 0xe53afbafu && k->guid[0] == 0xb7 ? KILN_ERR_BUFFER_TOO_SMALL : KILN_ERR_NOT_FOUND;
    };
    test_assets = &a;
    uint8_t g[16] = {0xb7, 0x05, 0x13, 0x0f};
    check(asset_served("keen::ObjectReference<keen::TerrainVoxelObjectDefinition>", g), "a terrainVoxelObject served as a terrain VoxelModelResource is loaded");
    check(asked_type == 0xe53afbafu, "TerrainVoxelObjectDefinition asks kiln.assets for keen::VoxelModelResource (0xe53afbaf)");
    check(asset_served("keen::ObjectReference<keen::VoxelObjectDefinition>", g) && asked_type == 0xe53afbafu, "a shape's voxelObject as before");
    g[0] = 0x11;
    check(!asset_served("keen::ObjectReference<keen::TerrainVoxelObjectDefinition>", g), "a terrain model nobody serves is not loaded");
    test_assets = nullptr;
}
void placeholder_programs() {
    using namespace kc;
    static KilnAssetsApi a{};
    a.header.size = sizeof a;
    a.resource_read = [](const KilnAssetKey* k, void*, size_t, size_t* n) -> KilnResult {
        *n = 64;
        return k->type == 0xd4922d88u && k->guid[0] == 0x6e && k->guid[15] == 0x02 ? KILN_ERR_BUFFER_TOO_SMALL : KILN_ERR_NOT_FOUND;
    };
    test_assets = &a;
    Schema s;
    Pools p;
    Field prog;
    prog.path = "equipment.program", prog.type_name = "keen::ImpactProgramReference", prog.bytes = 16, prog.ref = true;
    Field anim;
    anim.path = "equipment.equipmentEntityModelSetup.animation", anim.type_name = "keen::ObjectReference<keen::JointAnimation>",
    anim.bytes = 16, anim.ref = true;
    const ItemFind none = [](const std::string&) -> uintptr_t { return 0; };
    const std::string gone = "6b696c6e-6765-6d73-8000-000000000003";    // on_kill: no mod serves it now
    const std::string served = "6b696c6e-6765-6d73-8000-000000000002";  // on_crit: another mod's gem serves it
    const auto write_of = [](const KitbashOut& o, const Field* f) -> const RefWrite* {
        for (const RefWrite& w : o.writes)
            if (w.f == f) return &w;
        return nullptr;
    };
    const uint8_t zero[16] = {};

    KitbashOut ko;
    one_ref(s, prog, json(gone), none, p, &ko);
    one_ref(s, anim, json("61111111-2222-4333-8444-555555555555"), none, p, &ko);
    check(ko.problems.size() == 2 && !write_of(ko, &prog) && !write_of(ko, &anim), "unresolved references are problems, not writes");
    check(placeholder_clear_programs(&ko) == 1, "a placeholder clears its one unresolved program reference");
    const RefWrite* w = write_of(ko, &prog);
    check(w && std::memcmp(w->bytes, zero, 16) == 0, "the placeholder's program is none, not the base's");
    check(!write_of(ko, &anim), "another unresolved reference keeps the base's value");
    check(placeholder_clear_programs(&ko) == 1 && ko.writes.size() == 1, "clearing twice writes the field once");

    KitbashOut ok;
    one_ref(s, prog, json(served), none, p, &ok);
    check(ok.problems.empty() && placeholder_clear_programs(&ok) == 0, "a program another mod serves resolves: nothing cleared");
    w = write_of(ok, &prog);
    uint8_t want[16];
    guid_parse(served, want);
    check(w && std::memcmp(w->bytes, want, 16) == 0, "the placeholder runs that program (a trigger with no handler does nothing)");

    KitbashOut last;  // "program" then "refs" on one field: the later value wins, as for the writes
    one_ref(s, prog, json(gone), none, p, &last);
    one_ref(s, prog, json(served), none, p, &last);
    check(placeholder_clear_programs(&last) == 0, "a program reference resolved by a later key is not cleared");
    KitbashOut late;
    one_ref(s, prog, json(served), none, p, &late);
    one_ref(s, prog, json(gone), none, p, &late);
    check(placeholder_clear_programs(&late) == 1 && write_of(late, &prog) && std::memcmp(write_of(late, &prog)->bytes, zero, 16) == 0,
          "a later unresolved program reference is cleared over an earlier resolved one");

    Field oref = prog;
    oref.type_name = "keen::ObjectReference<keen::ImpactProgram>";
    KitbashOut obj;
    one_ref(s, oref, json(gone), none, p, &obj);
    check(placeholder_clear_programs(&obj) == 1, "an ObjectReference<keen::ImpactProgram> is a program reference too");
    test_assets = nullptr;
}

// 0.2.0-dev.32.37: a kitbash item's "perks" naming a mod's PerkBlocks: by the clone's GUID before any world registered it, by block
// name (the item's own mod), by "<mod>:<name>" and by clone name; a name nothing has is a problem a retry looks at again.
void perk_references() {
#if KC_GAMEDATA
    using namespace kc;
    test_fields.clear();
    for (int i = 0; i < 5; ++i) {
        Field r;r.path="perkReferences["+std::to_string(i)+"]";r.type_name="keen::PerkReference";r.offset=16*i;r.bytes=16;r.ref=true;
        Field d;d.path="perkIds["+std::to_string(i)+"]";d.type_name="keen::PerkId";d.offset=80+4*i;d.bytes=4;
        test_fields.push_back(r);test_fields.push_back(d);
    }
    Schema s;
    std::array<uint8_t,16> edge{},spark{};
    guid_parse("4837f7ba-f77c-5f53-be83-0ac4f0a21244",edge.data());guid_parse("5a1d0c2e-1111-5222-8333-444455556666",spark.data());
    test_perk_clones={{"fixture-perks.frost-edge",edge},{"other-mod.spark",spark}};
    const ItemFind none=[](const std::string&)->uintptr_t{return 0;};
    Pools p;
    const std::string mod="fixture-perks";
    set_kitbash_mod(&mod);
    KitbashOut ko;
    perks(s,json::array({"4837f7ba-f77c-5f53-be83-0ac4f0a21244","frost-edge","other-mod:spark","fixture-perks.frost-edge","frost-edgy"}),none,p,&ko);
    set_kitbash_mod(nullptr);
    check(ko.writes.size()==8,"four perk references resolve (GUID, own block name, mod:name, clone name): a reference and an id each");
    for (size_t i=0;i<ko.writes.size();i+=2) {
        const auto& g=ko.writes[i].f->path.rfind("perkReferences",0)==0?ko.writes[i]:ko.writes[i+1];
        const auto& id=ko.writes[i].f->path.rfind("perkIds",0)==0?ko.writes[i]:ko.writes[i+1];
        const bool is_spark=std::memcmp(g.bytes,spark.data(),16)==0;
        check(is_spark||std::memcmp(g.bytes,edge.data(),16)==0,"each names its clone's GUID");
        uint32_t want=fnv1a(is_spark?spark.data():edge.data(),16),got=0;std::memcpy(&got,id.bytes,4);
        check(got==want,"and the clone's id (FNV-1a of its GUID, as its world registers it)");
    }
    check(ko.problems.size()==1 && ko.problems[0].rfind("perks[4]: no perk \"frost-edgy\"",0)==0,"a name nothing has is a problem");
    check(ko.problems[0].find("the game has loaded")!=std::string::npos,"one a retry looks at again (a block may still be on its way)");
    // a bare block name is the item's own mod's only
    KitbashOut other;
    perks(s,json::array({"spark"}),none,p,&other);
    check(other.writes.empty() && other.problems.size()==1,"another mod's block by its bare name is not this item's");
    // an unknown GUID is still refused, and late
    KitbashOut unknown;
    perks(s,json::array({"4837f7ba-f77c-5f53-be83-0ac4f0a21245"}),none,p,&unknown);
    check(unknown.writes.empty() && unknown.problems.size()==1 && unknown.problems[0].find("the game has loaded")!=std::string::npos,
          "a GUID no clone and no loaded item has is still a problem");
    test_fields.clear();test_perk_clones.clear();
#endif
}

// "visualModels": the item's per-body models, a list of its own built once in Kiln's near memory, is noted for the item's
// equipment.visualModels header (moved_lists.h), so a view of the item's resource reads the list the header then names
void visual_models_noted() {
    using namespace kc;
    test_fields.clear();
    Field model;
    model.path = "equipment.visualModel", model.type_name = "keen::ObjectReference<keen::RenderModelResource>", model.offset = 0x40;
    model.bytes = 16, model.ref = true;
    test_fields.push_back(model);
    Schema s;
    s.special["equipment.visualModels"] = 0x60;
    alignas(16) static uint8_t item[0x80] = {};
    const uintptr_t self = reinterpret_cast<uintptr_t>(item);
    const ItemFind none = [](const std::string&) -> uintptr_t { return 0; };
    Pools p;
    const moved_lists::Recording moved;
    KitbashOut ko;
    visual_models(s, json::array({{{"mask", 1u}, {"model", "none"}}, {{"mask", 2u}, {"model", "none"}}}), none, p, &ko, self);
    check(ko.problems.empty() && ko.blobs.size() == 1 && ko.blobs[0].data && ko.blobs[0].count == 2,
          "two visual models: one list of the item's own in Kiln's near memory");
    check(!ko.blobs.empty() && moved_lists::in_block(self + 0x60, ko.blobs[0].data, 2 * kEquipmentModelSize),
          "that list is noted for the item's visualModels header (a view of the item's resource reads it)");
    test_fields.clear();
}

// 0.2.0-dev.32.37: newcontent.cpp's held warning of a "perks" reference not there yet, on a fake clock: nothing before 20 s,
// once at 20 s, never again; only "perks[...]" problems a retry may resolve are held.
void held_warning() {
    using namespace kc;
    const std::string held = std::string("perks[2]: no perk \"frost-edgy\" ") + kPerkPending;
    check(held_problem(held), "a perk name nothing has yet is held");
    check(!held_problem("perks[0]: wrong length (4 bytes, want 16)"), "a perk reference that can never resolve warns at once");
    check(!held_problem("model: no item \"x\" the game has loaded"), "a late problem of another field is not held");
    HeldWarning w;
    check(!w.due(50000), "nothing held: never due");
    w.start(1000);
    check(!w.due(1000) && !w.due(1000 + kHeldMs - 1), "not before 20 s");
    check(w.due(1000 + kHeldMs), "due at 20 s");
    check(!w.due(1000 + kHeldMs + 1) && !w.due(1000 + 10 * kHeldMs), "and only once");
    HeldWarning z;
    z.start(0);  // a clock reading 0 still starts it
    check(!z.due(kHeldMs - 1) && z.due(kHeldMs + 1), "a start at clock 0 counts too");
}

int main(int argc, char** argv) {
    try {
        perk_references();
        visual_models_noted();
        held_warning();
        table_references();
    pool_references_need_their_binding();
        malformed_entries();
        served_impact_programs();
        served_terrain_models();
        placeholder_programs();
        if (argc != 2) throw std::runtime_error("provide a new fixture directory");
        own_mod_models(argv[1]);
        std::printf("refs-test: %d checks passed, 0 failed\n", checks);
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr, "refs-test: FAIL: %s\n", e.what());
        return 1;
    }
}
