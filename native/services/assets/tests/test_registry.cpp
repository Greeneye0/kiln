// SPDX-License-Identifier: MIT
// kiln.assets' asset registry on the host (registry.h, DESIGN 6.1, decision 14): the real store (store.cpp, catalog.cpp,
// util.cpp) and registry.cpp, with the game faked as test_store.cpp fakes it (this file includes it, without its main). Every
// registration is a layer of one asset entry with its owner; the served layer is the store's (the last of a key or hash: old
// mods keep their bytes); the report names the layers, the winner and the conflict; removing a mod takes its layers off.
// No game, no Wine.
//   test_registry         every case, in order
#define main store_test_main
#include "test_store.cpp"
#undef main

#include <fstream>

#include "nlohmann/json.hpp"
#include "registry.h"

namespace {
using nlohmann::json;

// the Gate's owner table, as kiln.assets asks it in a game (gate_binder.cpp): owner -> mod, label, generation
std::map<KilnOwner, OwnerNameRec> g_names;
OwnerNameRec name_of(KilnOwner o) {
    const auto it = g_names.find(o);
    return it == g_names.end() ? OwnerNameRec{} : it->second;
}

json report() { return json::parse(store_registry_json()); }
const json* entry(const json& r, const std::string& id) {
    for (const json& e : r["entries"])
        if (e["id"] == id) return &e;
    return nullptr;
}
std::string layers_text(const json* e) {
    if (!e) return "<no entry>";
    std::string s;
    for (const json& l : (*e)["layers"])
        s += (s.empty() ? "" : ", ") + l.value("mod", l.value("who", std::string("?"))) + (l.value("served", false) ? "*" : "") +
             (l.contains("state") && l["state"] != "beneath" ? "(" + l["state"].get<std::string>() + ")" : "");
    return s;
}
}  // namespace

int main() {
    KilnApi api{};
    api.log = log_line;
    api.service = fake_service;
    g_api = &api;
    g_self = 1;
    set_owner_names(&name_of);
    const KilnOwner mod_a = 101, mod_b = 102, vfx_service = 103, gen1 = 104;
    g_names[mod_a] = {"retex-a", "retex-a", 0, true, false, {}};
    g_names[mod_b] = {"retex-b", "retex-b", 0, true, false, {}};
    g_names[vfx_service] = {"", "kiln.vfx", 1, true, false, {}};
    g_names[gen1] = {"new-mod", "new-mod", 1, true, false, {}};
    bool ok;
    const uint32_t item_type = type_hash("keen::ItemInfo", &ok);
    const uint32_t tex_type = type_hash("keen::RenderTextureResource", &ok);
    const Key item = key("22222222-3333-4444-5555-666666666666", item_type);
    const Key tex = key("66666666-7777-8888-9999-aaaaaaaaaaaa", tex_type);
    const Key fresh = key("44444444-5555-6666-7777-888888888888", item_type);
    g_game[item] = {kItemHandle, "GAME-ITEM"};
    g_game[tex] = {kIconHandle + 1, "GAME-TEX"};
    const std::string item_id = "game:resource.b5ce8765/22222222-3333-4444-5555-666666666666";
    const std::string tex_id = "game:texture/66666666-7777-8888-9999-aaaaaaaaaaaa";

    std::puts("-- 1: ids");
    {
        std::string why;
        const auto a = reg::parse_id(item_id, &why);
        check(a && a->form == reg::Id::Resource && a->type == item_type && std::memcmp(a->guid, item.g, 16) == 0 && a->part == 0,
              "a resource id names the key (type, GUID in the game's byte order, part)");
        check(reg::resource_id("game", item.type, item.g, 0, false) == item_id && reg::resource_id("game", tex.type, tex.g, 0, false) == tex_id,
              "and the key gives the id back (a kind with one type names the kind, any other type resource.<hash>)");
        check(reg::canonical(*reg::parse_id("retex-a:resource.b5ce8765/22222222-3333-4444-5555-666666666666", &why)) == reg::canonical(*a),
              "the namespace does not make another entry (one entry per key)");
        const auto p = reg::parse_id(item_id + "@24:4", &why);
        check(p && p->form == reg::Id::Place && p->offset == 24 && p->width == 4 && p->base == item_id, "a loaded scalar's id: <asset>@<offset>:<width>");
        check(!reg::parse_id(item_id + "@3:4", &why) && !reg::parse_id("game:wand/1", &why) && !reg::parse_id("nokind", &why) &&
                  !reg::parse_id("mod:file/../x.png", &why),
              "a misaligned scalar, an unknown kind, no kind, a path out of the folder: refused with a reason");
        const auto b = reg::parse_id("game:blob/85000-0a0b0c0d-01020304-a0b0c0d0", &why);
        check(b && b->form == reg::Id::Blob && b->size == 85000 && b->h0 == 0x0a0b0c0d && b->h2 == 0xa0b0c0d0, "a blob id names the hash");
        const auto f = reg::parse_id("retex-a:file/retex/Sword.png", &why);
        check(f && f->form == reg::Id::File && f->ns == "retex-a" && f->name == "retex/sword.png", "a file of the mod's assets folder");
        // INT3: the kinds with a capital (impactProgram, uiImage) parse as written (the id text is read lower case)
        const auto ip = reg::parse_id("game:impactProgram/22222222-3333-4444-5555-666666666666", &why);
        check(ip && ip->form == reg::Id::Resource && ip->kind == "impactProgram" && ip->type == 0xd4922d88u,
              "game:impactProgram/<guid>: a resource of keen::ImpactProgram (" + why + ")");
        const auto pr = reg::parse_id("my-mod:impactProgram/code/22222222-3333-4444-5555-666666666666", &why);
        check(pr && pr->form == reg::Id::Ref && pr->kind == "impactProgram" &&
                  reg::canonical(*pr) == "f:my-mod:impactProgram/code/22222222-3333-4444-5555-666666666666",
              "<mod>:impactProgram/<name>: a reference (" + why + ")");
        const auto ui = reg::parse_id("my-mod:uiImage/menu.icon", &why);
        check(ui && ui->form == reg::Id::Ref && ui->kind == "uiImage", "<mod>:uiImage/<name>: a reference (" + why + ")");
    }

    std::puts("-- 2: before the game's resources are up: layers are pending");
    {
        RegScope a({"resource", "manifest", "file:item.bin", "retex-a", "", ""});
        check(put(mod_a, item, "A-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "mod A's manifest override put");
    }
    json r = report();
    check(layers_text(entry(r, item_id)) == "retex-a*(pending)", "one layer, pending until the resource service is up: " + layers_text(entry(r, item_id)));
    g_S = 1;
    on_resource_system_ready(1);
    r = report();
    check(layers_text(entry(r, item_id)) == "retex-a*", "served once it is up: " + layers_text(entry(r, item_id)));

    std::puts("-- 3: two mods layer one asset: the later one is served, both are named, a conflict line");
    {
        RegScope b({"resource", "manifest", "file:item.bin", "retex-b", "", ""});
        check(put(mod_b, item, "B-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "mod B's override put");
    }
    check(read(item) == "B-ITEM" && by_handle(kItemHandle) == "B-ITEM", "the store serves B's bytes (unchanged rule: the last item of a key)");
    r = report();
    const json* e = entry(r, item_id);
    check(layers_text(e) == "retex-a, retex-b*", "the entry lists A beneath and B served: " + layers_text(e));
    check(e && (*e)["kind"] == "resource" && (*e)["game"] == true && (*e)["source"] == "file" && (*e)["winner"] == "retex-b",
          "kind resource, the game's asset, served from a mod's file, winner retex-b");
    check(e && (*e)["layers"][0]["origin"] == "manifest" && (*e)["layers"][0]["source"] == "file:item.bin" && (*e)["layers"][0]["generation"] == 0,
          "a layer names its origin, its file and its owner's generation");
    bool conflict = false;
    for (const json& c : r["conflicts"])
        conflict = conflict || (c["asset"] == item_id && c["winner"] == "retex-b" && c["losers"] == json::array({"retex-a"}) && c["kind"] == "overridden");
    check(conflict && r["counts"]["conflicts"] == 1, "registry.json's conflict line: retex-b over retex-a");

    std::puts("-- 4: the winner removed: the other one is served again, no conflict; both removed: no entry");
    op_revert_owner(mod_b);
    r = report();
    check(read(item) == "A-ITEM" && layers_text(entry(r, item_id)) == "retex-a*" && r["conflicts"].empty(), "A served alone: " + layers_text(entry(r, item_id)));
    op_revert_owner(mod_a);
    r = report();
    check(read(item) == "GAME-ITEM" && !entry(r, item_id) && r["counts"]["entries"] == 0, "the game's bytes again, no entry");

    std::puts("-- 5: a new resource is its mod's id; a code put says code; a skipped put is named");
    check(put(gen1, fresh, "NEW", KILN_ASSET_PUT_NEW) == KILN_OK, "a new resource");
    r = report();
    const std::string fresh_id = "new-mod:resource.b5ce8765/44444444-5555-6666-7777-888888888888";
    e = entry(r, fresh_id);
    check(e && (*e)["game"] == false && (*e)["source"] == "code" && (*e)["layers"][0]["generation"] == 1, "new-mod:..., source code, generation 1");
    check(put(gen1, item, "NEW-OVER-GAME", KILN_ASSET_PUT_NEW) == KILN_OK, "a 'new' put of a key the game has");
    r = report();
    e = entry(r, item_id);
    check(e && layers_text(e) == "new-mod(skipped: a new resource whose key the game has)" && (*e)["winner"].is_null(),
          "named as skipped, nothing served: " + layers_text(e));
    check(read(item) == "GAME-ITEM" && by_handle(kItemHandle) == "<not served>", "and the game's own bytes are what is read: " + read(item));
    check(put(gen1, fresh, "NEW-2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(fresh) == "NEW-2", "an override of its own new resource");
    r = report();
    e = entry(r, fresh_id);
    check(layers_text(e) == "new-mod*" && (*e)["game"] == false, "is served, and not named as skipped: " + layers_text(e));
    op_revert_owner(gen1);

    std::puts("-- 5b: a mod's new resource another mod overrides: one entry, who made it and who replaces it, whichever came first");
    for (const bool first : {true, false}) {
        if (first) put(mod_a, fresh, "A-OVER", KILN_ASSET_PUT_OVERRIDE);
        put(mod_b, fresh, "B-MADE", KILN_ASSET_PUT_NEW);
        if (!first) put(mod_a, fresh, "A-OVER", KILN_ASSET_PUT_OVERRIDE);
        r = report();
        const std::string made_id = "retex-b:resource.b5ce8765/44444444-5555-6666-7777-888888888888";
        e = entry(r, made_id);
        check(layers_text(e) == "retex-b, retex-a*" && (*e)["game"] == false && (*e)["winner"] == "retex-a" && read(fresh) == "A-OVER" && r["counts"]["entries"] == 1,
              "one entry under its maker's id, the maker beneath, the override served: " + layers_text(e));
        const json one = json::parse(store_registry_entry(made_id), nullptr, false);
        check(one.is_object() && layers_text(&one) == "retex-b, retex-a*", "the single entry says the same");
        check(r["conflicts"].size() == 1 && r["conflicts"][0]["winner"] == "retex-a" && r["conflicts"][0]["text"].get<std::string>().find("the resource it replaces") != std::string::npos,
              "its conflict line: " + (r["conflicts"].empty() ? std::string("<none>") : r["conflicts"][0]["text"].get<std::string>()));
        op_revert_owner(mod_b);
        r = report();
        e = r["entries"].empty() ? nullptr : &r["entries"][0];
        check(e && layers_text(e) == "retex-a(skipped: an override of a resource the game does not have)", "its maker gone, the override is skipped: " + layers_text(e));
        op_revert_owner(mod_a);
    }

    std::puts("-- 6: blobs: an override of the game's blob by two owners; a new blob is its mod's");
    const HashK game_hash{8, 0x11, 0x22, 0x33};
    const KilnContentHash gh = kch(game_hash);
    check(op_blob_override(mod_a, &gh, "AAAAAAAA", 8) == KILN_OK && op_blob_override(mod_b, &gh, "BBBBBBBB", 8) == KILN_OK, "two overrides");
    r = report();
    const std::string blob_id = "game:blob/8-00000011-00000022-00000033";
    check(layers_text(entry(r, blob_id)) == "retex-a, retex-b*" && blob(game_hash) == "BBBBBBBB", "B served: " + layers_text(entry(r, blob_id)));
    op_revert_owner(mod_a);
    op_revert_owner(mod_b);

    std::puts("-- 7: a retexture's blob is a layer of the texture, not an asset of its own");
    {
        RegScope t({"texture", "manifest", "file:retex/a.png", "retex-a", "", tex_id});
        check(op_blob_override(mod_a, &gh, "TTTTTTTT", 8) == KILN_OK, "the texture's pixels overridden (same size)");
    }
    r = report();
    check(layers_text(entry(r, tex_id)) == "retex-a*" && !entry(r, blob_id), "a layer of " + tex_id + ", no blob entry: " + layers_text(entry(r, tex_id)));
    check(entry(r, tex_id) && (*entry(r, tex_id))["kind"] == "texture", "kind texture");
    op_revert_owner(mod_a);
    check(!entry(report(), tex_id), "and gone with its mod");

    std::puts("-- 8: references Kiln's services declare: an entry each, and a use of the asset they name");
    const Key vfx_key = key("77777777-8888-9999-aaaa-bbbbbbbbbbbb", type_hash("keen::RenderMaterialResource", &ok));
    check(put(vfx_service, vfx_key, "MATERIAL", KILN_ASSET_PUT_NEW) == KILN_OK, "kiln.vfx serves a mod's built material");
    const std::string vfx_res = "kiln:material/77777777-8888-9999-aaaa-bbbbbbbbbbbb";
    const std::string decl = R"({"id": "fx-mod:vfx/fire_burst", "asset": ")" + vfx_res + R"(", "mod": "fx-mod", "label": "fx-mod:fire_burst", "state": "registered"})";
    check(op_ref_declare(vfx_service, KilnStr{decl.data(), decl.size()}) == KILN_OK, "kiln.vfx declares the block's reference");
    r = report();
    e = entry(r, "fx-mod:vfx/fire_burst");
    check(e && (*e)["kind"] == "vfx" && (*e)["layers"][0]["mod"] == "fx-mod" && (*e)["layers"][0]["who"] == "kiln.vfx",
          "fx-mod:vfx/fire_burst: kind vfx, the mod's, by kiln.vfx");
    const json* target = entry(r, vfx_res);
    check(target && (*target).contains("usedBy") && (*target)["usedBy"] == json::array({"fx-mod:vfx/fire_burst"}),
          "the VFX resource is used by the reference: " + (target ? target->dump() : std::string("<none>")));
    const std::string bad = R"({"id": "game:texture/66666666-7777-8888-9999-aaaaaaaaaaaa"})";
    check(op_ref_declare(vfx_service, KilnStr{bad.data(), bad.size()}) == KILN_ERR_INVALID_ARGUMENT, "a reference id is <mod>:<kind>/<name>, not a resource's");
    const std::string rid = "fx-mod:vfx/fire_burst";
    check(op_ref_remove(vfx_service, KilnStr{rid.data(), rid.size()}) == KILN_OK && !entry(report(), rid), "removed by its declarer");
    check(op_ref_declare(vfx_service, KilnStr{decl.data(), decl.size()}) == KILN_OK, "declared again");
    op_revert_owner(vfx_service);
    r = report();
    check(!entry(r, rid) && !entry(r, vfx_res), "and gone with its owner, as the resource");

    std::puts("-- 9: one entry's JSON (the Gate kind's journal)");
    {
        RegScope a({"resource", "gate", "game:resource.b5ce8765/22222222-3333-4444-5555-666666666666", "retex-a", "", ""});
        check(put(mod_a, item, "A2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a Gate layer");
    }
    const std::string one = store_registry_entry(item_id);
    check(!one.empty() && json::parse(one)["layers"][0]["origin"] == "gate", "store_registry_entry gives the entry: " + one.substr(0, 120));
    check(store_registry_entry(fresh_id).empty(), "no entry, no JSON");
    const uint64_t g0 = store_registry_generation();
    op_revert_owner(mod_a);
    check(store_registry_generation() > g0, "the generation moves with a layer");

    std::puts("-- 10: the report follows registry.json's schema (schema/state-registry.schema.json \"assets\" and its $defs)");
    {
        RegScope a({"resource", "manifest", "file:item.bin", "retex-a", "", ""});
        put(mod_a, item, "A", KILN_ASSET_PUT_OVERRIDE);
    }
    {
        RegScope b({"resource", "manifest", "file:item.bin", "retex-b", "a label", ""});
        put(mod_b, item, "B", KILN_ASSET_PUT_OVERRIDE);
    }
    std::string path = __FILE__;
    path = path.substr(0, path.rfind('/')) + "/../../../../schema/state-registry.schema.json";
    std::ifstream in(path);
    const json schema = json::parse(in, nullptr, false);
    check(schema.is_object() && schema["properties"].contains("assets"), "registry.json's schema has the assets member");
    if (schema.is_object() && schema["properties"].contains("assets")) {
        const json& top = schema["properties"]["assets"];
        const json& defs = schema["$defs"];
        auto fits = [](const json& obj, const json& spec, std::string* bad) {
            for (const auto& [k, v] : obj.items())
                if (!spec["properties"].contains(k)) return *bad = "unknown member " + k, false;
            for (const json& k : spec.value("required", json::array()))
                if (!obj.contains(k.get<std::string>())) return *bad = "missing " + k.get<std::string>(), false;
            return true;
        };
        r = report();
        std::string bad;
        bool all = fits(r, top, &bad) && fits(r["counts"], top["properties"]["counts"], &bad);
        for (const json& e : r["entries"]) {
            all = all && fits(e, defs["assetEntry"], &bad);
            for (const json& l : e["layers"]) all = all && fits(l, defs["assetLayer"], &bad);
            const json kinds = defs["assetEntry"]["properties"]["kind"]["enum"];
            all = all && std::find(kinds.begin(), kinds.end(), e["kind"]) != kinds.end();
        }
        for (const json& c : r["conflicts"]) all = all && fits(c, defs["assetConflict"], &bad);
        check(all && !r["conflicts"].empty(), "every member of the report is one the schema names, every required one there" + (bad.empty() ? "" : ": " + bad));
    }
    op_revert_owner(mod_a);
    op_revert_owner(mod_b);

    std::puts("-- 12: two stacks (owner Q1, DESIGN 3.2): a new-SDK mod's layer sits above every old-SDK layer, whatever the order");
    {
        // gen1 ("new-mod", generation 1) registers first, the old mods (generation 0) later: today's rule would serve the last
        check(put(gen1, item, "NEW-1", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(mod_a, item, "OLD-A", KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  put(mod_b, item, "OLD-B", KILN_ASSET_PUT_OVERRIDE) == KILN_OK,
              "a generation-1 override, then two generation-0 overrides of the same key");
        check(read(item) == "NEW-1" && by_handle(kItemHandle) == "NEW-1",
              "the generation-1 layer is served over the later generation-0 ones: " + read(item) + " / " + by_handle(kItemHandle));
        r = report();
        e = entry(r, item_id);
        check(layers_text(e) == "new-mod*, retex-a, retex-b" && e && (*e)["winner"] == "new-mod",
              "the report serves new-mod, the old mods beneath: " + layers_text(e));
        bool line = false;
        for (const json& c : r["conflicts"])
            if (c["asset"] == item_id)
                line = c["winner"] == "new-mod" && c["losers"] == json::array({"retex-a", "retex-b"}) &&
                       c["text"].get<std::string>().find("new-SDK") != std::string::npos;
        check(line, "its conflict line says the new-SDK layer sits above the old-SDK ones");
        op_revert_owner(gen1);
        check(read(item) == "OLD-B" && layers_text(entry(report(), item_id)) == "retex-a, retex-b*",
              "the generation-1 mod removed: the old mods keep today's order (the last one, B): " + read(item));
        op_revert_owner(mod_a);
        op_revert_owner(mod_b);
        check(read(item) == "GAME-ITEM", "all removed: the game's bytes");

        // blobs: the same rule, and the content catalog names the served registration
        const HashK hh{8, 0x44, 0x55, 0x66};
        const KilnContentHash kh = kch(hh);
        check(op_blob_override(gen1, &kh, "NNNNNNNN", 8) == KILN_OK && op_blob_override(mod_a, &kh, "AAAAAAAA", 8) == KILN_OK,
              "a generation-1 blob override, then a generation-0 one");
        check(blob(hh) == "NNNNNNNN", "the generation-1 blob is served: " + blob(hh));
        KilnBlobCatalogInfo ci = cat_info();
        KilnHandle ch = 0;
        check(op_catalog_open(mod_a, KILN_BLOB_CATALOG_REGISTRATIONS_ONLY, &ch, &ci) == KILN_OK, "the catalog opens");
        const std::vector<KilnBlobCatalogEntry> all = cat_all(ch, ci.total);
        const KilnBlobCatalogEntry* ce = cat_find(all, hh);
        check(ce && ce->selected_owner == gen1, "the catalog's served registration is the generation-1 one");
        op_catalog_close(ch);
        r = report();
        check(entry(r, "game:blob/8-00000044-00000055-00000066") &&
                  layers_text(entry(r, "game:blob/8-00000044-00000055-00000066")) == "new-mod*, retex-a",
              "the report agrees: " + layers_text(entry(r, "game:blob/8-00000044-00000055-00000066")));
        op_revert_owner(gen1);
        check(blob(hh) == "AAAAAAAA", "the generation-1 mod removed: the old mod's blob is served");
        op_revert_owner(mod_a);

        // a manifest's folder owner (no rule names it: the Gate does not know its generation) takes its folder's kiln.mod.json
        const KilnOwner folder = 106;
        {
            RegScope m({"resource", "manifest", "file:item.bin", "new-data", "", "", 1});
            check(put(folder, item, "NEW-DATA", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a generation-1 data-only mod's assets.json override");
        }
        check(put(mod_a, item, "OLD-A", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(item) == "NEW-DATA",
              "served over a later generation-0 override: " + read(item));
        r = report();
        e = entry(r, item_id);  // r keeps the report: entry() points into it
        check(e && (*e)["layers"][0]["generation"] == 1 && (*e)["layers"][1]["generation"] == 0, "the report names each layer's generation");
        op_revert_owner(folder);
        op_revert_owner(mod_a);

        // a Kiln service acting for a mod (kiln.vfx's cook) takes that mod's generation, never its own: an old mod's layer it
        // serves keeps today's place (the last registration), a new mod's sits above the old ones
        g_names[vfx_service].service = true;
        static std::map<std::string, int> mod_gens = {{"old-fx", 0}, {"new-fx", 1}};
        set_mod_generations([](const std::string& m) { return mod_gens.count(m) ? mod_gens[m] : 0; });
        const KilnAssetKey ik = ak(item);
        check(put(mod_a, item, "OLD-A", KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  op_vfx_resource_put(vfx_service, KilnStr{"old-fx", 6}, &ik, "VFX-OLD", 7, KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  read(item) == "VFX-OLD",
              "kiln.vfx for an old mod, after an old mod: the later one, as today: " + read(item));
        check(put(mod_b, item, "OLD-B", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(item) == "OLD-B",
              "a later old mod's layer is served over it (the service's own generation does not lift it): " + read(item));
        op_revert_owner(vfx_service);
        check(op_vfx_resource_put(vfx_service, KilnStr{"new-fx", 6}, &ik, "VFX-NEW", 7, KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
                  put(mod_a, item, "OLD-A2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(item) == "VFX-NEW",
              "kiln.vfx for a new mod: above the old mods, whatever the order: " + read(item));
        op_revert_owner(vfx_service);
        op_revert_owner(mod_a);
        op_revert_owner(mod_b);
        set_mod_generations(nullptr);
        g_names[vfx_service].service = false;
        check(read(item) == "GAME-ITEM", "all removed: the game's bytes");
    }

    std::puts("-- 11: cost (nothing per step: the registry is built when it is read, and kept until a layer changes)");
    {
        const uint32_t perf_type = 0x51515151u;
        for (int i = 0; i < 10000; ++i) {
            char g[40];
            std::snprintf(g, sizeof g, "99999999-0000-0000-0000-%012d", i);
            put(i % 2 ? mod_a : mod_b, key(g, perf_type), "P", KILN_ASSET_PUT_NEW);
        }
        const auto c0 = std::chrono::steady_clock::now();
        const std::string cold = store_registry_entry("retex-b:resource.51515151/99999999-0000-0000-0000-000000000002");
        const auto c1 = std::chrono::steady_clock::now();
        std::printf("COST 10,000 layers: one entry with no kept build (a Gate read after a change) %.3f ms\n",
                    std::chrono::duration<double, std::milli>(c1 - c0).count());
        check(!cold.empty() && json::parse(cold)["layers"].size() == 1, "one entry is built alone when no build is kept");
        const auto t0 = std::chrono::steady_clock::now();
        const std::string big = store_registry_json();
        const auto t1 = std::chrono::steady_clock::now();
        const std::string again = store_registry_entry("retex-a:resource.51515151/99999999-0000-0000-0000-000000000001");
        const auto t2 = std::chrono::steady_clock::now();
        const double build_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        const double cached_ms = std::chrono::duration<double, std::milli>(t2 - t1).count();
        std::printf("COST 10,000 layers: build and report %.1f ms (%zu bytes), one entry from the kept build %.3f ms\n", build_ms, big.size(), cached_ms);
        check(!again.empty() && json::parse(big)["counts"]["entries"] == 10000, "10,000 entries reported, one read from the kept build");
        op_revert_owner(mod_a);
        op_revert_owner(mod_b);
    }

    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
