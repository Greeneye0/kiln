// SPDX-License-Identifier: MIT
// kiln#130: an item tag reference (ItemInfo.tags[i].tag, an ItemTagReference) through gd::parse_leaf, the leaf encoder of
// every itemdata rule and data-pack item path. The game data cooks no keen::ItemTag resource: the tags it knows are the
// item registry's list (ItemRegistryResource.itemTags {tagGuid, labelId}). So a tag the list holds is accepted, any other
// GUID (a root item's identity among them) is refused by name, and the list is read through the reflection only.
// Voxel models (equipment.voxelObject, equipment.terrainVoxelObject): both editor types are cooked as one
// keen::VoxelModelResource {size, data, isTerrain} under the item's GUID, and the game data never mixes them (144 items
// name 67 shape models, isTerrain clear; 11 name 11 terrain models, isTerrain set). So each field takes only its own
// kind, read through the reflection. Drop tables (kiln#198: DefaultInventory.defaultInventory on a template clone): a GUID or a
// drops registry id, checked against what kiln.assets has (tables load on demand, so not against what is loaded); a game
// template keeps its table (drop_table_refusal). An icon's image (UiTexture.image, ObjectReference<keen::UiImage>): the editor type is
// cooked as keen::UiTextureResource under the same GUID, so a game perk's icon is checked against that (a client refused every one).
// Hand-made types and bytes on the host; no game.
#include "../gamedata_walk.cpp"

#include <cstdarg>
#include <filesystem>
#include <fstream>
#include <unistd.h>
#include <cstdio>
#include <stdexcept>

namespace kc {
const KilnApi* g_api = nullptr;
void logf(int, const char*, ...) {}
bool rd(uintptr_t address, void* out, size_t n) {
    if (!address) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
std::string read_blob_string(uintptr_t) { return {}; }
std::string data_dir() { return {}; }
bool path_exists(const std::string&) { return false; }
std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned a, b, c, d[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x", &a, &b, &c, &d[0], &d[1], &d[2], &d[3], &d[4], &d[5], &d[6], &d[7]) != 11) return false;
    const uint32_t aa = a;
    const uint16_t bb = static_cast<uint16_t>(b), cc = static_cast<uint16_t>(c);
    std::memcpy(out, &aa, 4), std::memcpy(out + 4, &bb, 2), std::memcpy(out + 6, &cc, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(d[i]);
    return true;
}
std::string guid_text(const uint8_t g[16]) {
    char t[40];
    std::snprintf(t, sizeof t, "%02x%02x%02x%02x", g[3], g[2], g[1], g[0]);
    return t;
}
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
// the scalar half of parse_leaf: not reached by a reference
const Field* Schema::find(const std::string&) const { return nullptr; }
KilnContentValue decode(const Field&, const uint8_t*) { return {}; }
bool encode(const Field&, const KilnContentValue&, uint8_t*, std::string* e) { if (e) *e = "scalar"; return false; }
double as_double(const KilnContentValue&) { return 0; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
Registry& reg(uint32_t) { static Registry r; return r; }
namespace gd {
const TType* TType::resolved() const { auto* t = this; for (int i = 0; i < 16 && t && t->kind == K_TYPEDEF; ++i) t = t->inner(); return t; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
// attr-gear R4: the world's skill tree as kiln.gamedata lists it (nodes by their 32-bit id); every other section is empty
std::set<uint32_t> g_skill_nodes;
GRegistry g_skills;
const GEntry* GRegistry::get(uint32_t id) const {
    static GEntry node;
    return this == &g_skills && g_skill_nodes.count(id) ? &node : nullptr;
}
const GEntry* GRegistry::lookup(const std::string&) const { return nullptr; }
GRegistry& greg(uint32_t section) {
    static GRegistry r;
    return section == KILN_GD_SKILLS ? g_skills : r;
}
bool buff_guid(uint32_t, uint8_t[16]) { return false; }
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc::gd;
int checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++checks;
}
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
// The client's reflection (26430625): ItemTagReference -> ObjectReference<ItemTag>; ItemRegistryResource.itemTags at +8,
// a BlobArray of 20-byte ItemTagInfo {tagGuid +0, labelId +16}.
TType guid_t, u32, item_tag, obj_ref, tag_ref, info, info_list, item_registry;
// keen::VoxelModelResource (client 26430625): size uint3 +0, data BlobArray<uint8> +12, isTerrain bool +20; 24 bytes.
TType u8, uint3, bytes_t, model, shape_def, terrain_def, shape_ref, terrain_ref;
// keen::ecs::DefaultInventoryReference -> ObjectReference<keen::ecs::DefaultInventorySetup> (server 27094742; cooked as
// keen::ecs::DefaultInventoryResource under the same GUID)
TType drop_setup, drop_obj_ref, drop_ref;
// attr-gear R4: keen::skilltree_nodes::NodeReference -> ObjectReference<keen::skilltree_nodes::Node> (server 27235125): no resource,
// a node id by the FNV-1a of the reference's 16 bytes
TType skill_node, skill_obj_ref, skill_ref;
// keen::ObjectReference<keen::LogicEntityTypeDefinition>: editor-only type cooked into keen::LogicSystemResource.entityTypes
// (LogicEntityTypeResource {typeId: LogicEntityTypeId {id: HashKey32 {value: uint32}}, ...}; client 27093864 / server 27094742).
// keen::ObjectReference<keen::UiImage> (UiTexture.image; client 27093864): cooked as keen::UiTextureResource (0xf9e86997)
TType ui_image, ui_image_ref;
// keen::ObjectReference<keen::BuffType> (a BuffTypeReference): buffs are records of the one collection, named by the registry
TType buff_type, buff_ref;
std::vector<uint8_t> ui_texture(56, 0);
const uint8_t icon_key[16] = {0x1c, 0x0e, 0x5a, 0x77};  // a game perk's icon (Perk_Armor_Cut's, as a UiTextureResource the client lists)
TType logic_u32, logic_hash32, logic_type_id, logic_entry, logic_entry_list, logic_system, logic_type_def, logic_type_ref;
std::vector<uint8_t> shape_model(24, 0), terrain_model(24, 0);
const uint8_t shape_key[16] = {0x5a, 1}, terrain_key[16] = {0x7e, 2};
std::vector<uint8_t> resource(4096, 0);
std::vector<uint8_t> logic_resource(4096, 0);
bool registry_listed = true;
bool logic_listed = true;
const uint8_t registry_key[16] = {0x72, 0xab, 0x1c, 0xb6};
const uint8_t logic_key[16] = {0xb0, 0x02, 0xc9, 0x9c, 0xf2, 0xde, 0x4f, 0x41, 0xa1, 0xf9, 0x7f, 0x7a, 0x9e, 0x79, 0x91, 0x98};
void types() {
    guid_t.name = "keen::Guid", guid_t.kind = K_GUID, guid_t.size = 16;
    u32.name = "keen::LocaTagId", u32.kind = K_U32, u32.size = 4;
    item_tag.name = "keen::ItemTag", item_tag.kind = K_STRUCT, item_tag.size = 16;
    obj_ref.name = "keen::ObjectReference<keen::ItemTag>", obj_ref.kind = K_REF, obj_ref.size = 16, obj_ref.inner_rec = rec(item_tag);
    tag_ref.name = "keen::ItemTagReference", tag_ref.kind = K_TYPEDEF, tag_ref.size = 16, tag_ref.inner_rec = rec(obj_ref);
    info.name = "keen::ItemTagInfo", info.kind = K_STRUCT, info.size = 20, info.fields = {{"tagGuid", rec(guid_t), 0}, {"labelId", rec(u32), 16}};
    info_list.name = "keen::BlobArray<keen::ItemTagInfo>", info_list.kind = K_BLOBARRAY, info_list.size = 8, info_list.inner_rec = rec(info);
    item_registry.name = "keen::ItemRegistryResource", item_registry.kind = K_STRUCT, item_registry.size = 72, item_registry.hash = 0x72ab1cb6u;
    item_registry.fields = {{"itemRefs", rec(info_list), 0}, {"itemTags", rec(info_list), 8}};
    u8.name = "keen::bool", u8.kind = K_BOOL, u8.size = 1;
    uint3.name = "keen::uint3", uint3.kind = K_STRUCT, uint3.size = 12;
    bytes_t.name = "keen::BlobArray<keen::uint8>", bytes_t.kind = K_BLOBARRAY, bytes_t.size = 8, bytes_t.inner_rec = rec(u8);
    model.name = "keen::VoxelModelResource", model.kind = K_STRUCT, model.size = 24, model.hash = 0xe53afbafu;
    model.fields = {{"size", rec(uint3), 0}, {"data", rec(bytes_t), 12}, {"isTerrain", rec(u8), 20}};
    shape_def.name = "keen::VoxelObjectDefinition", shape_def.kind = K_STRUCT;
    terrain_def.name = "keen::TerrainVoxelObjectDefinition", terrain_def.kind = K_STRUCT;
    shape_ref.name = "keen::ObjectReference<keen::VoxelObjectDefinition>", shape_ref.kind = K_REF, shape_ref.size = 16, shape_ref.inner_rec = rec(shape_def);
    terrain_ref.name = "keen::ObjectReference<keen::TerrainVoxelObjectDefinition>", terrain_ref.kind = K_REF, terrain_ref.size = 16,
    terrain_ref.inner_rec = rec(terrain_def);
    terrain_model[20] = 1;
    drop_setup.name = "keen::ecs::DefaultInventorySetup", drop_setup.kind = K_STRUCT;
    drop_obj_ref.name = "keen::ObjectReference<keen::ecs::DefaultInventorySetup>", drop_obj_ref.kind = K_REF, drop_obj_ref.size = 16,
    drop_obj_ref.inner_rec = rec(drop_setup);
    drop_ref.name = "keen::ecs::DefaultInventoryReference", drop_ref.kind = K_TYPEDEF, drop_ref.size = 16, drop_ref.inner_rec = rec(drop_obj_ref);
    skill_node.name = "keen::skilltree_nodes::Node", skill_node.kind = K_STRUCT, skill_node.size = 96;
    skill_obj_ref.name = "keen::ObjectReference<keen::skilltree_nodes::Node>", skill_obj_ref.kind = K_REF, skill_obj_ref.size = 16,
    skill_obj_ref.inner_rec = rec(skill_node);
    skill_ref.name = "keen::skilltree_nodes::NodeReference", skill_ref.kind = K_TYPEDEF, skill_ref.size = 16, skill_ref.inner_rec = rec(skill_obj_ref);
    ui_image.name = "keen::UiImage", ui_image.kind = K_STRUCT;
    ui_image_ref.name = "keen::ObjectReference<keen::UiImage>", ui_image_ref.kind = K_REF, ui_image_ref.size = 16, ui_image_ref.inner_rec = rec(ui_image);
    buff_type.name = "keen::BuffType", buff_type.kind = K_STRUCT;
    buff_ref.name = "keen::ObjectReference<keen::BuffType>", buff_ref.kind = K_REF, buff_ref.size = 16, buff_ref.inner_rec = rec(buff_type);
    logic_u32.name = "keen::uint32", logic_u32.kind = K_U32, logic_u32.size = 4;
    logic_hash32.name = "keen::HashKey32", logic_hash32.kind = K_STRUCT, logic_hash32.size = 4, logic_hash32.fields = {{"value", rec(logic_u32), 0}};
    logic_type_id.name = "keen::LogicEntityTypeId", logic_type_id.kind = K_STRUCT, logic_type_id.size = 4, logic_type_id.fields = {{"id", rec(logic_hash32), 0}};
    logic_entry.name = "keen::LogicEntityTypeResource", logic_entry.kind = K_STRUCT, logic_entry.size = 20, logic_entry.fields = {{"typeId", rec(logic_type_id), 0}};
    logic_entry_list.name = "keen::BlobArray<keen::LogicEntityTypeResource>", logic_entry_list.kind = K_BLOBARRAY, logic_entry_list.size = 8,
    logic_entry_list.inner_rec = rec(logic_entry);
    logic_system.name = "keen::LogicSystemResource", logic_system.kind = K_STRUCT, logic_system.size = 96,
    logic_system.hash = kc::fnv1a(std::string("keen::LogicSystemResource"));
    logic_system.fields = {{"entityTypes", rec(logic_entry_list), 0}};
    logic_type_def.name = "keen::LogicEntityTypeDefinition", logic_type_def.kind = K_STRUCT, logic_type_def.size = 16;
    logic_type_ref.name = "keen::ObjectReference<keen::LogicEntityTypeDefinition>", logic_type_ref.kind = K_REF, logic_type_ref.size = 16,
    logic_type_ref.inner_rec = rec(logic_type_def);
}
// LogicSystemResource.entityTypes: three logic entity types (vanilla door type 3c69cf61-bf54-434c-8484-a59e96cf945e -> 0x176ac5de among them)
void lay_out_logic(uint32_t n) {
    std::fill(logic_resource.begin(), logic_resource.end(), 0);
    const int32_t rel = 96;  // entityTypes at +0 -> array at +96
    std::memcpy(logic_resource.data() + 0, &rel, 4);
    std::memcpy(logic_resource.data() + 4, &n, 4);
    const char* guids[] = {
        "e45d428e-01d2-4d62-b57e-c257920ef92b",
        "3c69cf61-bf54-434c-8484-a59e96cf945e",
        "19a282ef-0cb6-46d2-8558-a5a5837c98fa",
    };
    for (uint32_t i = 0; i < n && i < 3; ++i) {
        uint8_t g[16]{};
        kc::guid_parse(guids[i], g);
        const uint32_t id = kc::fnv1a(g, 16);
        std::memcpy(logic_resource.data() + 96 + 20 * i, &id, 4);
    }
}
// itemTags: three tags (vanilla Overgrowth's brush tag among them), labels after each GUID
void lay_out(uint32_t n) {
    std::fill(resource.begin(), resource.end(), 0);
    const int32_t rel = 64 - 8;
    std::memcpy(resource.data() + 8, &rel, 4);
    std::memcpy(resource.data() + 12, &n, 4);
    const char* tags[] = {"dbb7fc02-04c8-43ad-acc3-0fa22233d71d", "ee3b266d-83e7-4239-8bdd-8e58fe12e9d1", "08aea6cf-e0e8-4d6c-8a29-a21f4693e006"};
    for (uint32_t i = 0; i < n && i < 3; ++i) {
        kc::guid_parse(tags[i], resource.data() + 64 + 20 * i);
        const uint32_t label = 0x69691905u;
        std::memcpy(resource.data() + 64 + 20 * i + 16, &label, 4);
    }
}
}  // namespace

namespace kc::gd {
const TType* type_hash(uint32_t h) { return h == item_registry.hash ? &item_registry : h == logic_system.hash ? &logic_system : nullptr; }
const TType* type_named(const std::string& n) {
    for (const TType* t : {&item_registry, &tag_ref, &obj_ref, &info, &item_tag, &model, &shape_def, &terrain_def, &shape_ref, &terrain_ref, &drop_setup, &drop_obj_ref,
                          &drop_ref, &logic_u32, &logic_hash32, &logic_type_id, &logic_entry, &logic_entry_list, &logic_system, &logic_type_def, &logic_type_ref,
                          &skill_node, &skill_obj_ref, &skill_ref, &ui_image, &ui_image_ref, &buff_type, &buff_ref})
        if (t->name == n) return t;
    return nullptr;
}
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* out) {
    out->clear();
    if (type == item_registry.hash && registry_listed) {
        std::array<uint8_t, 16> k{};
        std::memcpy(k.data(), registry_key, 16);
        out->push_back(k);
    }
    if (type == logic_system.hash && logic_listed) {
        std::array<uint8_t, 16> k{};
        std::memcpy(k.data(), logic_key, 16);
        out->push_back(k);
    }
    return true;
}
uintptr_t res_data(const uint8_t g[16], uint32_t type, uint64_t* size) {
    if (type == model.hash) {  // a loaded (or served) voxel model of either kind; nothing else answers for that type
        std::vector<uint8_t>* m = !std::memcmp(g, shape_key, 16) ? &shape_model : !std::memcmp(g, terrain_key, 16) ? &terrain_model : nullptr;
        if (!m) return 0;
        if (size) *size = m->size();
        return reinterpret_cast<uintptr_t>(m->data());
    }
    if (type == kc::fnv1a(std::string("keen::UiTextureResource")) && std::memcmp(g, icon_key, 16) == 0) {  // no resource has the editor type keen::UiImage
        if (size) *size = ui_texture.size();
        return reinterpret_cast<uintptr_t>(ui_texture.data());
    }
    if (type == logic_system.hash && std::memcmp(g, logic_key, 16) == 0) {
        if (size) *size = logic_resource.size();
        return reinterpret_cast<uintptr_t>(logic_resource.data());
    }
    if (type != item_registry.hash || std::memcmp(g, registry_key, 16)) return 0;  // no keen::ItemTag or keen::LogicEntityTypeDefinition resource exists
    if (size) *size = resource.size();
    return reinterpret_cast<uintptr_t>(resource.data());
}
}  // namespace kc::gd

namespace {
std::string err;
bool encode(const std::string& value, uint8_t out[16]) {
    kc::Field f;
    f.path = "tags[0].tag", f.type_name = "keen::ItemTagReference", f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(value), original, out, &reset, &err) && !reset;
}
// The 36-character text guid_parse above reads (its first three groups little-endian, as the game's GUIDs).
std::string guid36(const uint8_t g[16]) {
    char t[40];
    std::snprintf(t, sizeof t, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x", unsigned(g[0] | g[1] << 8 | g[2] << 16 | unsigned(g[3]) << 24),
                  unsigned(g[4] | g[5] << 8), unsigned(g[6] | g[7] << 8), g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return t;
}
bool encode_model(const char* field, const uint8_t g[16], uint8_t out[16]) {
    kc::Field f;
    f.path = std::string("equipment.") + field, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    f.type_name = std::string(field) == "terrainVoxelObject" ? terrain_ref.name : shape_ref.name;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(guid36(g)), original, out, &reset, &err) && !reset;
}
void voxel_models() {
    uint8_t out[16];
    check(encode_model("terrainVoxelObject", terrain_key, out) && !std::memcmp(out, terrain_key, 16),
          "a terrain shape's model (isTerrain set) is a terrainVoxelObject (it was refused as an unloaded editor type)");
    check(encode_model("voxelObject", shape_key, out) && !std::memcmp(out, shape_key, 16), "a shape's model (isTerrain clear) is a voxelObject");
    check(!encode_model("terrainVoxelObject", shape_key, out) && err.find("isTerrain") != std::string::npos,
          "a shape's model is no terrain model: refused, saying why");
    check(!encode_model("voxelObject", terrain_key, out) && err.find("isTerrain") != std::string::npos,
          "a terrain model is no shape's model: refused, saying why");
    const uint8_t nobody[16] = {0x11};
    check(!encode_model("terrainVoxelObject", nobody, out) && !encode_model("voxelObject", nobody, out), "a model nobody loads or serves is refused");
    model.fields = {{"size", rec(uint3), 0}, {"data", rec(bytes_t), 12}};
    check(!encode_model("terrainVoxelObject", terrain_key, out), "a build whose model type has no isTerrain field: refused, no offset guessed");
    model.fields = {{"size", rec(uint3), 0}, {"data", rec(bytes_t), 12}, {"isTerrain", rec(u8), 20}};
}
// What kiln.assets has as keen::ecs::DefaultInventoryResource: the gentian seedling's game table (9d99804b) and a mod's added
// copy (nightcrops:lily_seedling); the registry knows both ids.
uint8_t gentian_table[16], lily_table[16];
const uint32_t kDropResource = kc::fnv1a(std::string("keen::ecs::DefaultInventoryResource"));
bool drop_table_exists(const uint8_t g[16], uint32_t type) {
    return type == kDropResource && (!std::memcmp(g, gentian_table, 16) || !std::memcmp(g, lily_table, 16));
}
bool drop_table_guid(const std::string& id, uint8_t out[16], std::string* why) {
    if (id == "game:t5_plant_growth_yellow_gentian_seedling_0") return std::memcpy(out, gentian_table, 16), true;
    if (id == "nightcrops:lily_seedling") return std::memcpy(out, lily_table, 16), true;
    if (why) *why = "no drops entry " + id;
    return false;
}
bool encode_drop(const char* type_name, const std::string& value, uint8_t out[16]) {
    kc::Field f;
    f.path = "defaultInventory", f.type_name = type_name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(value), original, out, &reset, &err) && !reset;
}
void drop_tables() {
    kc::guid_parse("9d99804b-0d3f-4b3c-9a1e-5f2b7c6d8e01", gentian_table);
    kc::guid_parse("3c1f0a77-5e2d-5b8a-8c44-0e9d1a2b3c4d", lily_table);
    uint8_t out[16];
    // red before kiln#198: no hook is consulted and the editor type is no loaded resource, so every value was refused
    kc::gd::res_exists = &drop_table_exists;
    kc::registry_drop_table_guid = &drop_table_guid;
    for (const TType* t : {&drop_ref, &drop_obj_ref}) {
        check(encode_drop(t->name.c_str(), guid36(gentian_table), out) && !std::memcmp(out, gentian_table, 16),
              t->name + ": a game table's GUID is accepted (kiln.assets has it, loaded or not)");
        check(encode_drop(t->name.c_str(), "game:t5_plant_growth_yellow_gentian_seedling_0", out) && !std::memcmp(out, gentian_table, 16),
              t->name + ": a game table's drops id is written as its GUID");
        check(encode_drop(t->name.c_str(), "nightcrops:lily_seedling", out) && !std::memcmp(out, lily_table, 16),
              t->name + ": a table a mod added, by its drops id, is written as its served GUID");
    }
    check(!encode_drop(drop_ref.name.c_str(), "nightcrops:no_such_table", out) && err.find("is no drop table") != std::string::npos &&
              err.find("no drops entry nightcrops:no_such_table") != std::string::npos,
          "an id the drops registry lacks is refused, saying why");
    check(!encode_drop(drop_ref.name.c_str(), "lily_seedling", out) && err.find("drops registry id") != std::string::npos,
          "a bare name (no namespace) is no drops id: refused, saying what to give");
    check(!encode_drop(drop_ref.name.c_str(), guid36(shape_key), out) && err.find("is no drop table the game or a mod has") != std::string::npos,
          "a GUID kiln.assets has no table for is refused");
    check(encode_drop(drop_ref.name.c_str(), "none", out) && !std::any_of(out, out + 16, [](uint8_t b) { return b != 0; }), "none clears the reference");
    kc::registry_drop_table_guid = nullptr;
    check(!encode_drop(drop_ref.name.c_str(), "nightcrops:lily_seedling", out), "no registry stage: an id cannot be resolved, refused");
    kc::gd::res_exists = nullptr;
    check(!encode_drop(drop_ref.name.c_str(), guid36(gentian_table), out), "no kiln.assets: nothing to check a GUID against, refused");
    // where a table may be set: a template clone only
    kc::Field f;
    f.path = "DefaultInventory.defaultInventory", f.type_name = drop_ref.name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const kc::gjson id = "nightcrops:lily_seedling";
    check(drop_table_refusal(f, KILN_GD_TEMPLATES, true, id).empty(), "a template clone takes a drop table");
    const std::string why = drop_table_refusal(f, KILN_GD_TEMPLATES, false, id);
    check(why.find("a game template keeps its table") != std::string::npos && why.find("drops registry") != std::string::npos,
          "a game template is refused a drop table, saying what to do instead");
    check(drop_table_refusal(f, KILN_GD_TEMPLATES, false, kc::gjson::parse(R"({"reset": true})")).empty() &&
              drop_table_refusal(f, KILN_GD_TEMPLATES, false, kc::gjson::parse(R"({"mul": 1})")).empty(),
          "going back to the game template's own table stays allowed");
    kc::Field other = f;
    other.type_name = shape_ref.name;
    check(drop_table_refusal(other, KILN_GD_TEMPLATES, false, id).empty(), "other references on game templates are not touched");
}
void tags() {
    uint8_t out[16], want[16];
    lay_out(3);
    check(encode("08aea6cf-e0e8-4d6c-8a29-a21f4693e006", out) && kc::guid_parse("08aea6cf-e0e8-4d6c-8a29-a21f4693e006", want) && !std::memcmp(out, want, 16),
          "a tag the item registry lists is accepted and written as its GUID (it was refused as an unloaded keen::ItemTag resource)");
    check(encode("dbb7fc02-04c8-43ad-acc3-0fa22233d71d", out), "and so is the first one");
    check(!encode("c585cd2f-1111-4222-8333-444455556666", out) && err.find("is not an item tag the game knows") != std::string::npos,
          "a root item's GUID is no tag of the registry: refused, saying why");
    check(encode("none", out) && !std::any_of(out, out + 16, [](uint8_t b) { return b != 0; }), "none clears the reference");
    lay_out(2);
    check(!encode("08aea6cf-e0e8-4d6c-8a29-a21f4693e006", out), "only the entries the list counts: a third GUID past its count is not read");
    registry_listed = false;
    lay_out(3);
    check(!encode("08aea6cf-e0e8-4d6c-8a29-a21f4693e006", out), "no item registry resource: nothing to check against, refused");
    registry_listed = true;
    item_registry.fields = {{"itemRefs", rec(info_list), 0}};
    check(!encode("08aea6cf-e0e8-4d6c-8a29-a21f4693e006", out), "a build whose registry has no itemTags field: refused, no offset guessed");
    item_registry.fields = {{"itemRefs", rec(info_list), 0}, {"itemTags", rec(info_list), 8}};
}
bool encode_logic_type(const std::string& value, uint8_t out[16]) {
    kc::Field f;
    f.path = "LogicGraphNodeComponent.type", f.type_name = logic_type_ref.name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(value), original, out, &reset, &err) && !reset;
}
void logic_entity_types() {
    uint8_t out[16], want[16];
    lay_out_logic(3);
    check(kc::guid_parse("3c69cf61-bf54-434c-8484-a59e96cf945e", want) && kc::fnv1a(want, 16) == 0x176ac5deu,
          "sanity: door logic entity type GUID hashes to 0x176ac5de");
    check(encode_logic_type("3c69cf61-bf54-434c-8484-a59e96cf945e", out) && !std::memcmp(out, want, 16),
          "a logic entity type listed in LogicSystemResource.entityTypes is accepted and written as its GUID");
    check(encode_logic_type("e45d428e-01d2-4d62-b57e-c257920ef92b", out), "the first listed logic entity type is accepted");
    check(!encode_logic_type("c585cd2f-1111-4222-8333-444455556666", out) &&
              err.find("is not a logic entity type the game knows") != std::string::npos &&
              err.find("LogicSystemResource.entityTypes") != std::string::npos,
          "an unknown GUID (not in LogicSystemResource.entityTypes) is refused, saying why");
    check(encode_logic_type("none", out) && !std::any_of(out, out + 16, [](uint8_t b) { return b != 0; }),
          "none clears a LogicEntityTypeDefinition reference");
    lay_out_logic(2);
    check(!encode_logic_type("19a282ef-0cb6-46d2-8558-a5a5837c98fa", out),
          "only entries within entityTypes.count are checked");
    logic_listed = false;
    lay_out_logic(3);
    check(!encode_logic_type("3c69cf61-bf54-434c-8484-a59e96cf945e", out),
          "no LogicSystemResource loaded: refused");
    logic_listed = true;
    logic_system.fields.clear();
    check(!encode_logic_type("3c69cf61-bf54-434c-8484-a59e96cf945e", out),
          "a build whose LogicSystemResource has no entityTypes field: refused, no offset guessed");
    logic_system.fields = {{"entityTypes", rec(logic_entry_list), 0}};
    logic_entry.fields.clear();
    check(!encode_logic_type("3c69cf61-bf54-434c-8484-a59e96cf945e", out),
          "a build whose LogicEntityTypeResource has no typeId field: refused, no offset guessed");
    logic_entry.fields = {{"typeId", rec(logic_type_id), 0}};
    {
        kc::gd::ResourceReadScope outer(shape_model.data(), shape_model.size());
        check(encode_logic_type("3c69cf61-bf54-434c-8484-a59e96cf945e", out),
              "valid logic entity type succeeds even when an unrelated ResourceReadScope is active");
    }
    {
        const int32_t oob_rel = 4096;
        std::memcpy(logic_resource.data() + 0, &oob_rel, 4);
        check(!encode_logic_type("3c69cf61-bf54-434c-8484-a59e96cf945e", out),
              "out-of-bounds entityTypes array in LogicSystemResource is refused");
        lay_out_logic(3);
    }
}
const uint8_t lazy_icon[16] = {0x3d, 0x77, 0x10, 0x09};
bool ui_texture_exists(const uint8_t g[16], uint32_t type) {
    return type == kc::fnv1a(std::string("keen::UiTextureResource")) && (!std::memcmp(g, icon_key, 16) || !std::memcmp(g, lazy_icon, 16));
}
bool encode_icon(const std::string& value, uint8_t out[16]) {
    kc::Field f;
    f.path = "icon.image", f.type_name = ui_image_ref.name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(value), original, out, &reset, &err) && !reset;
}
// 32.37 (More Spells on a client): a perk block's icon by game-perk name copies that perk's icon.image; a client checked the GUID against
// the editor type keen::UiImage, which no resource has, so every one was refused and the perk kept the starter's icon. (A dedicated
// server checks none: it loads no UI textures.) This binary plays a client (main: host_is_server false).
void ui_images() {
    uint8_t out[16];
    check(kc::fnv1a(std::string("keen::UiTextureResource")) == 0xf9e86997u, "sanity: the UI texture cache's key type is keen::UiTextureResource's hash");
    check(encode_icon(guid36(icon_key), out) && !std::memcmp(out, icon_key, 16),
          "a game icon's GUID (a UiTextureResource the client has) is accepted on a client: " + err);
    const uint8_t nobody[16] = {0x42, 0x42};
    check(!encode_icon(guid36(nobody), out) && err.find("is not a loaded keen::ObjectReference<keen::UiImage>") != std::string::npos,
          "a GUID no UI texture has stays refused (the UI texture cache stops the game on a key it does not know): " + err);
    check(encode_icon("none", out) && !std::any_of(out, out + 16, [](uint8_t b) { return b != 0; }), "none clears the icon");
    // a UI texture kiln.assets has but that is not resident (loaded on demand): accepted, as the cache lists every one of the directory
    kc::gd::res_exists = &ui_texture_exists;
    check(encode_icon(guid36(lazy_icon), out) && !std::memcmp(out, lazy_icon, 16), "a UI texture kiln.assets has, not loaded yet, is accepted: " + err);
    check(!encode_icon(guid36(nobody), out), "one kiln.assets lacks stays refused");
    kc::gd::res_exists = nullptr;
    check(!encode_icon(guid36(lazy_icon), out), "and with nothing to ask, an image not loaded is refused");
}
}  // namespace

// attr-gear R4: a skill node reference (a release's requiredSkill / forbiddenSkill) takes a GUID whose FNV-1a is a node of the world's
// tree, the game's own bytes or Kiln's (the registry's node_ref_bytes); none clears it; a name or a node the tree lacks is refused.
bool encode_skill(const std::string& value, uint8_t out[16]) {
    kc::Field f;
    f.path = "events[keen::actor::SpawnEntityEvent#3].requiredSkill", f.type_name = skill_ref.name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(value), original, out, &reset, &err) && !reset;
}
void skill_nodes() {
    uint8_t out[16], multi[16];
    check(kc::guid_parse("036fd20e-45cf-4b3a-ac28-3345cf304229", multi) && kc::fnv1a(multi, 16) == 0xbd804792u, "sanity: Multi Shot's GUID hashes to its node id");
    kc::gd::g_skill_nodes = {0xbd804792u, 0x4475e8ddu};
    check(encode_skill("036fd20e-45cf-4b3a-ac28-3345cf304229", out) && !std::memcmp(out, multi, 16), "the game's reference to a node of the tree is written as is");
    // Kiln's 16 bytes for the node 0x4475e8dd ("kiln.skill." then five solved bytes), as text
    const uint8_t kiln[16] = {0x6b, 0x69, 0x6c, 0x6e, 0x2e, 0x73, 0x6b, 0x69, 0x6c, 0x6c, 0x2e, 0x00, 0x24, 0x02, 0xad, 0x38};
    check(kc::fnv1a(kiln, 16) == 0x4475e8ddu && encode_skill(guid36(kiln), out) && !std::memcmp(out, kiln, 16),
          "Kiln's bytes for a node (as the content sync carries them) are accepted");
    check(encode_skill("none", out) && !std::any_of(out, out + 16, [](uint8_t b) { return b != 0; }), "none clears the reference");
    check(!encode_skill("c406e9b4-0779-4e88-9cc1-145ade604dee", out) && err.find("names no skill node of this world's tree") != std::string::npos &&
              err.find("b66eb956") != std::string::npos,
          "a node the world's tree lacks is refused, with its id: " + err);
    check(!encode_skill("MultiShot", out) && err.find("is not a GUID") != std::string::npos, "a name is refused: " + err);
    kc::gd::g_skill_nodes.clear();
    check(!encode_skill("036fd20e-45cf-4b3a-ac28-3345cf304229", out), "no tree in this world: refused");
}

// b-332 (a player's report, More Spells on a game build older than the 2026-12-01 update): a content pack named two perks only
// newer builds have, and Kiln said '"<name>" is neither a GUID nor the name of a template, sequence or perk', which read as a
// bad name in the mod. A name the game data lacks says that this build's data lacks it, which build runs (the Steam build id
// of Kiln's record of the exe, the build pack's record when one stands in, else an unverified game build) and that another
// build may have it, in one line. The same for an item ("item:<name>") and a buff by name.
namespace build_fake {
const char kSha[] = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77";
std::filesystem::path release_dir, pack_dir, empty_dir;
KilnResult KILN_CALL build_info(KilnBuildInfo* out) {
    out->side = KILN_SIDE_CLIENT;
    std::snprintf(out->exe_sha256, sizeof out->exe_sha256, "%s", kSha);
    return KILN_OK;
}
KilnResult answer(const std::filesystem::path& p, char* b, size_t cap, size_t* n) {
    const std::string v = p.string();
    if (v.size() > cap) return KILN_ERR_INVALID_ARGUMENT;
    std::memcpy(b, v.data(), v.size());
    *n = v.size();
    return KILN_OK;
}
KilnResult KILN_CALL release_path(int32_t kind, char* b, size_t cap, size_t* n) {
    return kind == KILN_PATH_KILN ? answer(release_dir, b, cap, n) : KILN_ERR_NOT_FOUND;  // no build pack
}
KilnResult KILN_CALL pack_path(int32_t kind, char* b, size_t cap, size_t* n) {
    return kind == KILN_PATH_KILN ? answer(release_dir, b, cap, n) : kind == KILN_PATH_PACK ? answer(pack_dir, b, cap, n) : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL unknown_path(int32_t kind, char* b, size_t cap, size_t* n) {
    return kind == KILN_PATH_KILN ? answer(empty_dir, b, cap, n) : KILN_ERR_NOT_FOUND;  // no record of this exe
}
void record(const std::filesystem::path& root, long long steam_build) {
    const auto dir = root / "sigdb" / "builds" / "client";
    std::filesystem::create_directories(dir);
    std::ofstream(dir / (std::string(kSha) + ".json")) << "{\"sha256\": \"" << kSha << "\", \"side\": \"client\", \"record\": 2, \"steam_build\": "
                                                       << steam_build << ", \"svn\": 1287369, \"verified\": true}";
}
}  // namespace build_fake

bool encode_buff(const std::string& value, uint8_t out[16]) {
    kc::Field f;
    f.path = "buffs[0].buffType", f.type_name = buff_ref.name, f.bytes = 16, f.vt = KILN_CV_GUID, f.ref = true;
    const uint8_t original[16] = {};
    bool reset = false;
    err.clear();
    return parse_leaf(f, kc::gjson(value), original, out, &reset, &err) && !reset;
}
void missing_names() {
    namespace bf = build_fake;
    const auto root = std::filesystem::temp_directory_path() / ("kiln-itemtag-builds-" + std::to_string(::getpid()));
    std::filesystem::remove_all(root);
    bf::release_dir = root / "kiln", bf::pack_dir = root / "kiln" / "packs" / "p", bf::empty_dir = root / "empty";
    bf::record(bf::release_dir, 26430625);
    bf::record(bf::pack_dir, 27234833);
    std::filesystem::create_directories(bf::empty_dir);
    KilnApi release{}, pack{}, unknown{};
    release.build_info = pack.build_info = unknown.build_info = &bf::build_info;
    release.path = &bf::release_path, pack.path = &bf::pack_path, unknown.path = &bf::unknown_path;
    const std::string tail = "; a newer or older game build may have it)";
    const auto perk = [](const char* build, const std::string& tail) {
        return "this game build's data has no template, sequence or perk named \"Perk_Resistance_Poison_T2\" (" + std::string(build) + tail;
    };
    uint8_t out[16];
    // the message is made after the call (a check's arguments are evaluated in any order)
    const auto refused = [&](bool encoded, const std::string& want, const std::string& what) {
        check(!encoded && err == want, what + ": " + err + " (want: " + want + ")");
    };
    kc::g_api = nullptr;
    refused(encode_icon("Perk_Resistance_Poison_T2", out), perk("an unverified game build", tail),
            "a name the game data lacks, with no core to name the build");
    kc::g_api = &release;
    refused(encode_icon("Perk_Resistance_Poison_T2", out), perk("game build 26430625", tail),
            "...names the running build by the Steam build id of Kiln's record of the exe");
    check(err.find('\n') == std::string::npos && err.find("game build's data has no") != std::string::npos, "one line, grep-friendly: " + err);
    refused(encode_icon("item:Item_Nope", out), "this game build's data has no item named \"Item_Nope\" (game build 26430625" + tail,
            "an item by name the game data lacks says the same");
    refused(encode_buff("Buff_Nope", out), "this game build's data has no buff named \"Buff_Nope\" (game build 26430625" + tail,
            "and so does a buff by name");
    kc::g_api = &pack;
    refused(encode_icon("Perk_Resistance_Poison_T2", out), perk("game build 27234833", tail),
            "a build pack's record stands in for the release's, as the core reads it");
    kc::g_api = &unknown;
    refused(encode_icon("Perk_Resistance_Poison_T2", out), perk("an unverified game build", tail),
            "no record of the running exe: an unverified game build");
    // b-332 review: a record counts as the core reads one (config.cpp build_verified): its sha256 names this exe, its side (if
    // given) is this side, and comments are allowed. The build name is read once per core table, so each case gets its own.
    const auto file = bf::empty_dir / "sigdb" / "builds" / "client" / (std::string(bf::kSha) + ".json");
    std::filesystem::create_directories(file.parent_path());
    static KilnApi tables[4]{};  // one per case, each at its own address (the cache is keyed by the table)
    size_t used = 0;
    const auto with_record = [&](const std::string& text, const char* build, const std::string& what) {
        std::ofstream(file, std::ios::trunc) << text;
        KilnApi& fresh = tables[used++];
        fresh.build_info = &bf::build_info, fresh.path = &bf::unknown_path;
        kc::g_api = &fresh;
        refused(encode_icon("Perk_Resistance_Poison_T2", out), perk(build, tail), what);
        kc::g_api = nullptr;
    };
    const std::string other(64, 'b');
    with_record("{\"sha256\": \"" + other + "\", \"side\": \"client\", \"steam_build\": 26430625}", "an unverified game build",
                "a record of another exe is no record of this one");
    with_record("{\"sha256\": \"" + std::string(bf::kSha) + "\", \"side\": \"server\", \"steam_build\": 26430625}", "an unverified game build",
                "...nor is a record of the other side");
    with_record("// kept by hand\n{\"sha256\": \"" + std::string(bf::kSha) + "\", /* side */ \"side\": \"client\", \"steam_build\": 26430625}",
                "game build 26430625", "a record with comments reads, as the core reads it");
    with_record("{\"sha256\": \"" + std::string(bf::kSha) + "\", \"svn\": 1287369}", "game exe 5d9ef2f140b8",
                "a record with no Steam build id names the exe");
    kc::g_api = nullptr;
    std::filesystem::remove_all(root);
}

int main() {
    host_is_server = false;  // a game client: what a client checks (a dedicated server checks no UI image), before the first reference
    types();
    try {
        tags();
        voxel_models();
        drop_tables();
        logic_entity_types();
        skill_nodes();
        ui_images();
        missing_names();
        std::printf("itemtag-test: %d checks passed, 0 failed\n", checks);
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr, "itemtag-test: FAIL: %s\n", e.what());
        return 1;
    }
}
