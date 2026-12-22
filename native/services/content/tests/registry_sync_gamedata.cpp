// SPDX-License-Identifier: MIT
// Real gamedata slot metadata, export and section application; only the game's reflection/memory facade is synthetic.
#include "../gamedata.h"
#define gd_item_config_slot sync_real_gd_item_config_slot
#define gd_section_entry sync_real_gd_section_entry
#define gd_value_slot sync_real_gd_value_slot
#define gd_shown_config sync_real_gd_shown_config
#define gd_list_size sync_real_gd_list_size
#define gd_event_slots sync_real_gd_event_slots
#define gd_variant_slots sync_real_gd_variant_slots
#define gd_section_written sync_real_gd_section_written
#define gd_ui_scale sync_real_gd_ui_scale
#define gd_item_rows sync_real_gd_item_rows
#define gd_item_row_slot sync_real_gd_item_row_slot
#define gd_item_config_add sync_real_gd_item_config_add
#include "../gamedata_packs.cpp"
#include "../gamedata_res.cpp"

namespace kc::gd {
namespace {
TType balance_type, integer_type, item_type, perk_type;  // perk_type: keen::PerkReference, a 16-byte reference
constexpr const char* balance_guid = "82706b40-61b1-4b8f-8b23-dcec6971bda1";
}
const TType* type_named(const std::string& name) { return name == "keen::BalancingTable" ? &balance_type : nullptr; }
const TType* type_hash(uint32_t) { return nullptr; }
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return nullptr; }
const TField* TType::field(const std::string&) const { return nullptr; }
const TType* TField::type() const { return nullptr; }
bool identity_field(const std::string&) { return false; }
bool leaf_of(const TType* t, Field* f) {
    if (t == &perk_type) {
        f->bytes = 16, f->vt = KILN_CV_GUID, f->ref = true, f->writable = true, f->type_name = "keen::PerkReference";
        return true;
    }
    if (t != &integer_type) return false;
    f->bytes = 4, f->vt = KILN_CV_INT, f->writable = true, f->type_name = "keen::uint32";
    return true;
}
bool resolve(Root, Node root, const std::string& path, std::vector<Resolved>* out, std::string* why, bool* missing) {
    if (missing) *missing = false;
    auto add = [&](const std::string& name, uint32_t offset) {
        Resolved r; r.path = name, r.node = Node{&integer_type, root.addr + offset}; out->push_back(r);
    };
    if (root.t == &item_type) {  // an item's perks: perkReferences[i] and perkIds[i]
        for (uint32_t i = 0; i < 5; ++i) {
            const std::string at = "[" + std::to_string(i) + "]";
            if (path == "perkIds" + at) return add(path, 0x80 + i * 4), true;
            if (path != "perkReferences" + at) continue;
            Resolved r; r.path = path, r.node = Node{&perk_type, root.addr + 0x30 + i * 16}; out->push_back(r);
            return true;
        }
        *why = "no synthetic member " + path;
        return false;
    }
    if (path == "playerLevelCap") add(path, 0x10);
    else if (path == "skillPointsPerLevel") add(path, 0xb4);
    else if (path == "experienceNeedPerLevel[*]")
        for (uint32_t i = 0; i < 5; ++i) add("experienceNeedPerLevel[" + std::to_string(i) + "]", 0x1d8 + i * 4);
    else {
        for (uint32_t i = 0; i < 5; ++i)
            if (path == "experienceNeedPerLevel[" + std::to_string(i) + "]") { add(path, 0x1d8 + i * 4); return true; }
        *why = "no synthetic member " + path;
        return false;
    }
    return true;
}
gjson leaf_json(const Field& f, const uint8_t* bytes, bool) { return f.ref ? gjson(guid_text(bytes)) : gjson(decode(f, bytes).i); }
bool parse_leaf(const Field& f, const gjson& json, const uint8_t* original, uint8_t* out, bool* reset, std::string* why) {
    *reset = json.is_object() && json.value("reset", false);
    if (*reset) return true;
    if (f.ref) {  // a GUID, or {"mul": 1}: the game's own
        if (json.is_string()) return guid_parse(json.get<std::string>(), out);
        std::memcpy(out, original, 16);
        return json.value("mul", 0) == 1;
    }
    const double value = json.is_number() ? json.get<double>() : decode(f, original).i * json.value("mul", 1.0) + json.value("add", 0.0);
    KilnContentValue v{}; v.type = KILN_CV_INT, v.i = static_cast<int64_t>(value);
    return encode(f, v, out, why);
}
bool blob_array(uintptr_t, uintptr_t*, uint32_t*) { return false; }
bool blob_variant(uintptr_t, uint32_t*, uintptr_t*, uint32_t*) { return false; }
std::string blob_string(uintptr_t) { return {}; }
std::string config_name(uint32_t) { return "?"; }
std::vector<uint32_t> config_ids(const std::string&) { return {}; }
bool config_exemplar(uint32_t, Exemplar*, std::string* why) { *why = "no config in this fixture"; return false; }
uint64_t generation() { return 1; }
gjson clones_export(uint32_t) { return gjson::array(); }
void buffs_sync() {}
void gd_pack_add(KilnOwner, uint32_t, const gjson&, const std::string&, ApplyResult*) { throw std::runtime_error("unexpected clone"); }
}  // namespace kc::gd

namespace kc {
const KilnAssetsApi* assets_api() { return nullptr; }
bool clones_registry_known(const uint8_t*) { return false; }
bool nc_is_new(uint32_t, uint32_t) { return false; }
void sync_balance_world(uintptr_t resident) {
    auto& r = gd::greg(KILN_GD_BALANCE);
    r.clear();
    gd::balance_type.name = "keen::BalancingTable", gd::balance_type.hash = 0x9398e747, gd::balance_type.size = 0x2b0;
    gd::integer_type.kind = gd::K_U32, gd::integer_type.size = 4;
    r.section = KILN_GD_BALANCE, r.label = "balance", r.qtype = "keen::BalancingTable", r.type = &gd::balance_type, r.root = gd::Root::Plain;
    gd::GEntry e;
    guid_parse(gd::balance_guid, e.guid);
    e.id = fnv1a(e.guid, 16), e.name = "Balance", e.addr = resident;
    r.add(std::move(e)); r.available = true;
}
ApplyResult sync_balance_apply(KilnOwner owner, const std::string& json) {
    ApplyResult result;
    gd_pack_sections(owner, sync_seq_base(owner, "server sync"), gjson::parse(json), "server sync", &result);  // content.cpp t_apply_json's
    return result;
}
// An item of the game in kiln.gamedata's items section (its perks alone)
void sync_item_world(uint32_t id, uintptr_t at) {
    auto& r = gd::greg(KILN_GD_ITEMS);
    r.clear();
    gd::item_type.name = "keen::ItemInfo", gd::item_type.size = 0x100;
    gd::perk_type.size = 16;
    r.section = KILN_GD_ITEMS, r.label = "items", r.qtype = "keen::ItemInfo", r.type = &gd::item_type, r.root = gd::Root::Plain;
    gd::GEntry e;
    e.id = id, e.name = "Item", e.addr = at;
    r.add(std::move(e)); r.available = true;
}
}  // namespace kc
