// SPDX-License-Identifier: MIT
// The particle modules' binding layouts (cook/bindings.cpp, cook/bindings.json): the game's lists decoded from each build's
// vfx/vfx.gpc (tests/fixtures), the committed data checked against them, the layout each build gets at boot, the late check, and a
// layout that moves a slot (made up here: no game build has one yet), for which the modules are rebuilt. No game, no GPU.
//   tests/bindings_test.sh
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <stdexcept>
#include <string>

#include "../cook/vfxcook.h"

namespace fs = std::filesystem;
using namespace kvb;

static int g_checks = 0;
static void require(bool ok, const std::string& what) {
    ++g_checks;
    if (!ok) throw std::runtime_error("bindings: " + what);
}

static Bytes slurp(const fs::path& p) {
    std::ifstream f(p, std::ios::binary);
    return Bytes(std::istreambuf_iterator<char>(f), {});
}

static std::vector<GpcBinding> list_of(const Bytes& gpc, const std::string& layout = "VfxUpdateDescriptorSetLayout") {
    std::vector<GpcBinding> l;
    require(read_gpc_bindings(gpc.data(), gpc.size(), layout, &l), "the fixture's list reads: " + layout);
    return l;
}

static bool same(const GpcBinding& a, const GpcBinding& b) { return a.name == b.name && a.type == b.type && a.stride == b.stride; }

// The set-1 bindings a module decorates, sorted.
static std::vector<uint32_t> set1(const uint8_t* p, size_t n) {
    std::vector<uint32_t> v;
    for (const auto& [set, binding] : module_bindings(p, n))
        if (set == 1) v.push_back(binding);
    std::sort(v.begin(), v.end());
    return v;
}

int main(int argc, char** argv) {
    require(argc == 3, "usage: test_bindings FIXTURES REPO");
    const fs::path fixtures = argv[1], repo = argv[2];
    const Bytes now = slurp(fixtures / "vfx-f4783aed.gpc"), before = slurp(fixtures / "vfx-e69e178e.gpc");
    require(now.size() == 7656 && before.size() == 7656, "both fixtures are there");

    // 1. The lists. 27054636 / 27063612: 84 bindings; 26430625: 83, the same without g_cellData at 81.
    const std::vector<GpcBinding> ln = list_of(now), lb = list_of(before);
    require(ln.size() == 84 && binding_hash(ln) == 0xf4783aedu, "27063612's list: 84 bindings, hash f4783aed (the 32.10 log's)");
    require(lb.size() == 83 && binding_hash(lb) == 0xe69e178eu, "26430625's list: 83 bindings, hash e69e178e (what the modules were built against)");
    for (size_t i = 0; i < 81; ++i) require(same(ln[i], lb[i]), "binding " + std::to_string(i) + " is the same on both");
    require(ln[81].name == "g_cellData" && ln[81].type == 9 && ln[81].stride == 16, "the update added g_cellData (StructuredBuffer, 16) at 81");
    require(ln[82].name == "g_breadcrumbsStartedMarkers" && lb[81].name == ln[82].name, "the started breadcrumbs moved from 81 to 82");
    require(ln[83].name == "g_breadcrumbsFinishedMarkers" && lb[82].name == ln[83].name, "the finished breadcrumbs moved from 82 to 83");
    require(ln[0].name == "g_update" && ln[0].type == 7 && ln[0].stride == 1392, "g_update is the 1392-byte uniform buffer at 0");
    {
        uint32_t h = 0, n = 0;
        require(binding_hash_of_gpc(now.data(), now.size(), &h, &n) && h == 0xf4783aedu && n == 84, "binding_hash_of_gpc agrees");
        // a cut resource is refused, or (cut after everything the list needs) read whole; never read past its end (ASan watches the
        // exact-size copies, every length)
        size_t refused = 0;
        for (size_t cut = 0; cut < now.size(); ++cut) {
            const Bytes part(now.begin(), now.begin() + static_cast<std::ptrdiff_t>(cut));
            std::vector<GpcBinding> l;
            if (!read_gpc_bindings(part.data(), part.size(), &l)) {
                ++refused;
                continue;
            }
            require(l.size() == ln.size() && std::equal(l.begin(), l.end(), ln.begin(), same), "a gpc cut at " + std::to_string(cut) + " reads whole or not at all");
        }
        require(refused > now.size() / 2, "most cuts are refused");
        Bytes wild = now;
        const int32_t far = 0x7fffff00;
        std::memcpy(wild.data() + 0x28, &far, 4);
        std::vector<GpcBinding> l;
        require(!read_gpc_bindings(wild.data(), wild.size(), &l), "an offset out of the resource is refused");
    }

    // 2. The committed data, against those lists.
    const BindingLayouts& all = binding_layouts();
    require(binding_layouts_error().empty(), "cook/bindings.json parses: " + binding_layouts_error());
    require(all.made_for == 0xe69e178eu && all.layouts.size() == 2, "made for e69e178e, 2 layouts");
    for (const BindingLayout& L : all.layouts) {
        char name[32];
        std::snprintf(name, sizeof name, "vfx-%08x.gpc", L.hash);
        const Bytes gpc = slurp(fixtures / name);
        const std::vector<GpcBinding> l = list_of(gpc);
        require(binding_hash(l) == L.hash && l.size() == L.count, std::string(name) + ": the hash and count bindings.json says");
        // 13 + kiln_model's 7 model-instance slots (24, 25, 26, 37, 43, 44, 45; api-appearance D) + kiln_decal's 35 and 36 + the grass list's
        // 11 and 12 (kiln_decal_grass)
        require(L.sets.size() == 2 && L.sets.at(0).slots.size() == 1 && L.sets.at(1).slots.size() == 24, "sets 0 and 1 cover all 25 used bindings");
        for (const auto& [number, set] : L.sets) {
            const auto actual = list_of(gpc, set.layout);
            for (const auto& [game_name, s] : set.slots) {
                require(s.binding < actual.size() && actual[s.binding].name == game_name && actual[s.binding].type == s.type && actual[s.binding].stride == s.stride,
                        std::string(name) + ": set " + std::to_string(number) + " binding " + std::to_string(s.binding) + " matches its contract");
            }
        }
        const BindingSlot& counter = L.sets.at(0).slots.at("g_counterBuffer");
        require(counter.binding == 2 && counter.type == 10 && counter.stride == 0, "the global counter is binding 2, RWByteAddressBuffer, stride 0");
    }
    // Every descriptor of every committed module, in every set, is exactly covered by madeFor's contract.
    {
        std::set<std::pair<uint32_t, uint32_t>> slots, used;
        for (const auto& [number, set] : all.find(all.made_for)->sets)
            for (const auto& [name, s] : set.slots) slots.emplace(number, s.binding);
        const ModuleInfo& hooked = linkable_sprite();
        for (const ModuleInfo* m : {&starter_module(Module::Emitter), &starter_module(Module::Sprite), &starter_module(Module::Light), &starter_module(Module::Model),
                                    &starter_module(Module::Decal), &starter_module(Module::DecalGrass), &hooked}) {
            for (const auto& sb : module_bindings(m->data, m->size)) {
                require(slots.count(sb), std::string(m->name) + " binds only declared slots");
                used.insert(sb);
            }
            require(!set1(m->data, m->size).empty(), std::string(m->name) + " has set-1 bindings");
        }
        require(slots == used, "the contracts include every used descriptor and no unused ones");
    }

    // 3. Which layout a build gets at boot: its row, else the newest.
    {
        bool listed = false;
        const BindingLayout* p = all.for_build("5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77", &listed);
        require(p && p->hash == 0xe69e178eu && listed, "26430625 gets e69e178e");
        p = all.for_build("9DC2F50DBC4E1734E75BDFC1F76CBA141E5013529FA2B6B3F1AF04398470253C", &listed);
        require(p && p->hash == 0xf4783aedu && listed, "27054636 gets f4783aed (the sha256 in any case)");
        p = all.for_build("20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d", &listed);
        require(p && p->hash == 0xf4783aedu && listed, "27063612 gets f4783aed");
        p = all.for_build("12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33", &listed);
        require(p && p->hash == 0xf4783aedu && listed, "27093864 gets f4783aed (its vfx.gpc is 27063612's, byte for byte)");
        p = all.for_build("598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6", &listed);
        require(p && p->hash == 0xf4783aedu && listed, "27234833 gets f4783aed (its vfx.gpc is 27093864's, byte for byte)");
        p = all.for_build(std::string(64, 'a'), &listed);
        require(p && p->hash == 0xf4783aedu && !listed, "a build not listed gets the newest layout");
        p = all.for_build("", &listed);
        require(p && p->hash == 0xf4783aedu && !listed, "an unknown exe too");
    }
    // ...and the modules for both real layouts are the committed ones, untouched
    for (const BindingLayout& L : all.layouts) {
        ModuleSet set;
        std::string why;
        require(module_set_for(all, L, &set, &why) && why.empty(), "a module set for each layout: " + why);
        require(set.layout == L.hash && set.moves.empty(), "no slot moves on a real layout");
        for (Module m : {Module::Emitter, Module::Sprite, Module::Light, Module::Model, Module::Decal, Module::DecalGrass})
            require(set.starter(m).data == starter_module(m).data && set.starter(m).hash == starter_module(m).hash, "the committed module itself");
        require(set.decals_off.empty() && set.grass_off.empty(), "both real layouts hold the decal and grass slots");
        Bytes linked(linkable_sprite().data, linkable_sprite().data + linkable_sprite().size);
        const Bytes copy = linked;
        require(set.apply(&linked, &why) && linked == copy, "a linked sprite is served as linked");
    }

    // 4. The late check: the game's list against the layout the modules were built for.
    {
        BindingCheck c = check_bindings(all, all.made_for, now.data(), now.size());
        require(c.found && c.ok && c.hash == 0xf4783aedu && c.count == 84 && c.layout && c.layout->hash == 0xf4783aedu,
                "27063612's list passes with the committed modules (32.10 refused it)");
        c = check_bindings(all, 0xf4783aedu, before.data(), before.size());
        require(c.ok && c.layout && c.layout->hash == 0xe69e178eu, "26430625's list passes with modules built for f4783aed (same slots)");
        c = check_bindings(all, 0, now.data(), now.size());
        require(c.ok, "0: the committed modules");
        // an unknown list keeps the refusal: g_update's stride changed
        Bytes odd = now;
        std::vector<GpcBinding> l = list_of(odd);
        l[0].stride = 1408;
        uint32_t h = binding_hash(l);
        // g_update's record in the fixture (GpcResource +0x28 -> the layouts, +0x0c -> the bindings; a record's stride at +0x10)
        auto at = [&](size_t field, uint32_t* n) {
            int32_t rel;
            std::memcpy(&rel, odd.data() + field, 4);
            std::memcpy(n, odd.data() + field + 4, 4);
            return field + static_cast<size_t>(static_cast<int64_t>(rel));
        };
        bool patched = false;
        uint32_t nl = 0;
        const size_t layouts = at(0x28, &nl);
        for (uint32_t i = 0; i < nl && !patched; ++i) {
            uint32_t len = 0, nb = 0;
            const size_t name = at(layouts + size_t{i} * 28, &len);
            if (std::string(reinterpret_cast<const char*>(odd.data() + name), len) != "VfxUpdateDescriptorSetLayout") continue;
            const size_t rec = at(layouts + size_t{i} * 28 + 0x0c, &nb);
            const uint32_t stride = 1408;
            std::memcpy(odd.data() + rec + 0x10, &stride, 4);
            patched = true;
        }
        c = check_bindings(all, all.made_for, odd.data(), odd.size());
        require(patched && c.found && !c.ok && !c.layout && c.hash == h, "an unknown list is refused");
        require(c.why.find("e69e178e") != std::string::npos && c.why.find("f4783aed") != std::string::npos, "the refusal names the layouts Kiln knows: " + c.why);
        c = check_bindings(all, all.made_for, now.data(), 0x30);
        require(!c.found && !c.ok && !c.why.empty(), "no list, no particles");
        BindingLayouts none;
        c = check_bindings(none, 0, now.data(), now.size());
        require(c.found && !c.ok, "without Kiln's list nothing passes");
        c = check_binding_lists(all, 0xf4783aedu, {{1, ln}});
        require(c.found && !c.ok && c.why.find("set 0 binding 2") != std::string::npos, "a missing global list refuses the used binding: " + c.why);
        for (int field = 0; field < 3; ++field) {
            BindingLayouts changed = all;
            BindingLayout& target = changed.layouts.back();
            BindingSlot& counter = target.sets.at(0).slots.at("g_counterBuffer");
            if (field == 0) ++counter.binding;
            else if (field == 1) ++counter.type;
            else ++counter.stride;
            ModuleSet set;
            std::string why;
            require(!module_set_for(changed, target, &set, &why) && why.find("set 0 binding 2") != std::string::npos,
                    "a changed global binding is refused, never remapped: " + why);
            c = check_bindings(changed, 0, now.data(), now.size());
            require(!c.ok && c.why.find("set 0 binding") != std::string::npos, "the committed-module fallback cannot admit that layout: " + c.why);
        }
    }

    // 5. A layout that moves slots (made up: one binding more at 5 shifts 9..45 by one). Its modules are rebuilt for it.
    {
        std::vector<GpcBinding> moved = ln;
        moved.insert(moved.begin() + 5, GpcBinding{"g_somethingNew", 9, 4});
        const uint32_t mh = binding_hash(moved);
        std::ifstream jf(repo / "native/services/vfx/cook/bindings.json", std::ios::binary);
        ojson doc = ojson::parse(std::string(std::istreambuf_iterator<char>(jf), {}));
        ojson L = doc["layouts"].back();
        char hx[16];
        std::snprintf(hx, sizeof hx, "%08x", mh);
        L["hash"] = hx;
        L["count"] = moved.size();
        L["seen"] = "made up";
        for (ojson& set : L["sets"])
            if (set["set"] == 1)
                for (ojson& slot : set["bindings"])
                    for (size_t i = 0; i < moved.size(); ++i)
                        if (slot["name"] == moved[i].name) slot["binding"] = i;
        doc["layouts"].push_back(L);
        doc["builds"].push_back({{"exe", std::string(64, 'b')}, {"steamBuild", 1}, {"layout", hx}});
        BindingLayouts with;
        std::string why;
        require(parse_binding_layouts(doc.dump(), &with, &why), "the made-up layout parses: " + why);
        const BindingLayout* ml = with.for_build(std::string(64, 'b'));
        require(ml && ml->hash == mh, "its build gets it");
        ModuleSet set;
        require(module_set_for(with, *ml, &set, &why), "a module set for it: " + why);
        // kiln_model's model-instance slots (24, 25, 26, 37, 43, 44, 45) move with the rest
        const std::map<uint32_t, uint32_t> want = {{9, 10},  {10, 11}, {11, 12}, {12, 13}, {13, 14}, {17, 18}, {24, 25}, {25, 26}, {26, 27}, {37, 38},
                                                   {35, 36}, {36, 37}, {39, 40}, {40, 41}, {41, 42}, {42, 43}, {43, 44}, {44, 45}, {45, 46}};
        require(set.moves == want, "the slots at 9..45 move by one; 0..4 stay");
        for (Module m : {Module::Emitter, Module::Sprite, Module::Light, Module::Model, Module::Decal, Module::DecalGrass}) {
            const ModuleInfo a = starter_module(m), b = set.starter(m);
            require(b.size == a.size && !(b.hash == a.hash) && check_module(b.data, b.size).empty(), std::string(a.name) + ": rebuilt, same shape");
            std::vector<uint32_t> expect;
            for (uint32_t x : set1(a.data, a.size)) expect.push_back(want.count(x) ? want.at(x) : x);
            std::sort(expect.begin(), expect.end());
            require(set1(b.data, b.size) == expect, std::string(a.name) + ": each set-1 binding moved to its slot's number");
            // nothing but the binding numbers differs
            size_t diff = 0;
            for (size_t i = 0; i < a.size; ++i) diff += a.data[i] != b.data[i];
            require(diff > 0 && diff <= 4 * set1(a.data, a.size).size(), std::string(a.name) + ": only binding words change");
        }
        // a mod's hooks linked into Kiln's sprite get the same moves
        const Bytes swirl = slurp(repo / "mods/samples/ShaderSample/shaders/build/swirl.spv");
        Bytes linked;
        require(link_hook_module(swirl.data(), swirl.size(), &linked, nullptr).empty(), "the sample's hooks link");
        const std::vector<uint32_t> before_move = set1(linked.data(), linked.size());
        require(set.apply(&linked, &why) && check_module(linked.data(), linked.size()).empty(), "the linked module moves: " + why);
        std::vector<uint32_t> expect;
        for (uint32_t x : before_move) expect.push_back(want.count(x) ? want.at(x) : x);
        std::sort(expect.begin(), expect.end());
        require(set1(linked.data(), linked.size()) == expect, "the linked module's bindings moved");
        // the late check: the moved list passes only with modules built for it
        const auto global = list_of(now, "GlobalDescriptorSetLayout");
        BindingCheck c = check_binding_lists(with, mh, {{0, global}, {1, moved}});
        require(c.ok && c.layout == ml, "the moved list passes with modules built for it");
        c = check_binding_lists(with, with.made_for, {{0, global}, {1, moved}});
        require(!c.ok && c.layout == ml && c.why.find("built") != std::string::npos, "and not with the committed ones: " + c.why);
        c = check_binding_lists(with, mh, {{0, global}, {1, ln}});
        require(!c.ok && c.layout && c.layout->hash == 0xf4783aedu, "nor modules built for it on f4783aed");
        // a list whose hash is listed but whose slot isn't where the data says is refused (the data is checked, not trusted)
        BindingLayouts lying = with;
        for (BindingLayout& x : lying.layouts)
            if (x.hash == 0xf4783aedu) x.sets.at(1).slots.at("g_emitterStates").binding = 14;
        c = check_binding_lists(lying, 0xf4783aedu, {{0, global}, {1, ln}});
        require(!c.ok && c.why.find("g_emitterStates") != std::string::npos, "a slot not where Kiln's list says is refused: " + c.why);

        // the cook serves the rebuilt modules and its VFX name them
        ModInput mod;
        mod.id = "bindings-test";
        mod.dir = (fs::temp_directory_path()).string();
        mod.documents.emplace_back("test", R"({"format":1,"vfx":{"spark":{"particles":[{"burst":4}]},"glow":{"light":{"radius":3}}}})");
        CookOptions plain, moved_opt;
        moved_opt.modules = &set;
        const CookResult r0 = cook_mods({mod}, plain), r1 = cook_mods({mod}, moved_opt);
        require(r0.errors.empty() && r1.errors.empty() && r0.blocks.size() == 2 && r1.blocks.size() == 2, "both cook");
        auto has = [](const CookResult& r, const ContentHash& h) {
            return std::any_of(r.blobs.begin(), r.blobs.end(), [&](const ServedBlob& b) { return b.hash == h; });
        };
        for (Module m : {Module::Emitter, Module::Sprite, Module::Light}) {
            require(has(r0, starter_module(m).hash) && !has(r0, set.starter(m).hash), "the plain cook serves the committed modules");
            require(has(r1, set.starter(m).hash) && !has(r1, starter_module(m).hash), "the moved cook serves only the rebuilt ones");
        }
        auto names = [](const CookResult& r, const ContentHash& h) {
            for (const ServedResource& s : r.resources)
                if (s.type == kTypeVfx)
                    for (size_t o = 0; o + sizeof h <= s.data.size(); o += 4)
                        if (std::memcmp(s.data.data() + o, &h, sizeof h) == 0) return true;
            return false;
        };
        require(names(r1, set.starter(Module::Sprite).hash) && !names(r1, starter_module(Module::Sprite).hash), "its VFX name the rebuilt sprite");
        require(names(r0, starter_module(Module::Sprite).hash), "the plain VFX name the committed sprite");
        // and a set for a real layout cooks byte for byte as before
        ModuleSet same_set;
        require(module_set_for(all, all.layouts.back(), &same_set, &why), "f4783aed's set");
        CookOptions real;
        real.modules = &same_set;
        const CookResult r2 = cook_mods({mod}, real);
        require(r2.resources.size() == r0.resources.size() && r2.blobs.size() == r0.blobs.size(), "f4783aed cooks as the committed modules");
        for (size_t i = 0; i < r0.resources.size(); ++i) require(r2.resources[i].data == r0.resources[i].data, "the same bytes");
    }

    // 5b. A decal module that is no module turns off decals only: the effects still play without them.
    {
        ModuleSet broken;
        broken.code[static_cast<int>(Module::Decal)] = Bytes(64, 0x5a);
        ModInput mod;
        mod.id = "bindings-test";
        mod.dir = (fs::temp_directory_path()).string();
        mod.documents.emplace_back("test", R"({"format":1,"vfx":{"both":{"particles":[{"burst":4}],"decals":[{"texture":"none.png"}]},"flat":{"decals":[{"texture":"none.png"}]}}})");
        CookOptions opt;
        opt.modules = &broken;
        const CookResult r = cook_mods({mod}, opt);
        require(r.blocks.size() == 1 && r.blocks[0].name == "both" && r.blocks[0].decals == 0, "the particles are built, the decal is left out");
        require(r.warnings.size() == 1 && r.warnings[0].find("kiln_decal") != std::string::npos, "and the warning names the module");
        require(r.errors.size() == 1 && r.errors[0].find("only ground decals") != std::string::npos, "an effect that is only a decal says why it is not built");
        broken.code[static_cast<int>(Module::Light)] = Bytes(64, 0x5a);
        require(cook_mods({mod}, opt).blocks.empty(), "any other bad module still refuses everything");
    }

    // 5c. A grass module that is no module turns off flattening only: decals are built and draw as with flattenGrass 0.
    {
        ModuleSet broken;
        broken.code[static_cast<int>(Module::DecalGrass)] = Bytes(64, 0x5a);
        const fs::path dir = fs::temp_directory_path() / "kiln-bindings-grass";
        fs::create_directories(dir);
        static constexpr uint8_t kWhite4[] = {0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52, 0x00,
                                            0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0x04, 0x08, 0x06, 0x00, 0x00, 0x00, 0xa9, 0xf1, 0x9e, 0x7e, 0x00,
                                            0x00, 0x00, 0x0f, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9c, 0x63, 0xf8, 0x8f, 0x06, 0x18, 0x48, 0x17, 0x00,
                                            0x00, 0x78, 0x3c, 0x3f, 0xc1, 0x58, 0xee, 0x29, 0xa8, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4e, 0x44,
                                            0xae, 0x42, 0x60, 0x82};   // a 4x4 opaque white PNG
        std::ofstream(dir / "dot.png", std::ios::binary).write(reinterpret_cast<const char*>(kWhite4), sizeof kWhite4);
        ModInput mod;
        mod.id = "bindings-test";
        mod.dir = dir.string();
        mod.documents.emplace_back("test", R"({"format":1,"vfx":{"pool":{"decals":[{"texture":"dot.png"}]},"two":{"decals":[{"texture":"dot.png"}]}}})");
        CookOptions opt, plain;
        opt.modules = &broken;
        const CookResult r = cook_mods({mod}, opt), flat = cook_mods({mod}, plain);
        require(r.errors.empty() && r.blocks.size() == 2 && r.blocks[0].decals == 1, "the decals are built");
        require(r.warnings.size() == 1 && r.warnings[0].find("kiln_decal_grass") != std::string::npos, "one warning names the module");
        auto has = [](const CookResult& c, const ContentHash& h) {
            return std::any_of(c.blobs.begin(), c.blobs.end(), [&](const ServedBlob& b) { return b.hash == h; });
        };
        require(has(r, starter_module(Module::Decal).hash) && !has(r, starter_module(Module::DecalGrass).hash), "with the plain decal module");
        require(has(flat, starter_module(Module::DecalGrass).hash), "without the fault, the grass module");
        fs::remove_all(dir);
    }

    // 6. The decal slots are judged alone: a change to one (made up) turns off decals only. The other modules are built and pass
    // as before; a change to any other slot still turns everything off.
    {
        BindingCheck intact = check_bindings(all, all.made_for, now.data(), now.size());
        require(intact.ok && intact.decals_ok && intact.decals_why.empty(), "the game's list holds the decal slots: " + intact.decals_why);
        require(intact.grass_ok && intact.grass_why.empty(), "and the grass list's: " + intact.grass_why);
        for (const char* name : {"g_decalUnsortedList", "g_decalSortData"}) {
            for (int field = 0; field < 3; ++field) {
                BindingLayouts changed = all;
                BindingLayout& target = changed.layouts.back();
                if (field == 2) {
                    target.sets.at(1).slots.erase(name);
                } else {
                    BindingSlot& slot = target.sets.at(1).slots.at(name);
                    if (field == 0) ++slot.type;
                    else slot.stride += 16;
                }
                const std::string what = std::string(name) + (field == 0 ? " type" : field == 1 ? " stride" : " missing");
                ModuleSet set;
                std::string why;
                require(module_set_for(changed, target, &set, &why), "the other modules are still built: " + what + ": " + why);
                require(set.decals_off.find(name) != std::string::npos, "and decals are off, naming the slot: " + what + ": " + set.decals_off);
                for (Module m : {Module::Emitter, Module::Sprite, Module::Light, Module::Model})
                    require(set.starter(m).data == starter_module(m).data, "the particle modules are the committed ones: " + what);
                if (field == 2) continue;   // the late check walks the listed slots; bindings.json's check keeps every slot listed
                const BindingCheck c = check_bindings(changed, 0, now.data(), now.size());
                require(c.ok, "particles pass the late check: " + what + ": " + c.why);
                require(!c.decals_ok && c.decals_why.find(name) != std::string::npos, "decals do not: " + what + ": " + c.decals_why);
                require(!c.grass_ok, "nor grass under them: " + what);
            }
        }
        // The grass list's slots are judged alone too: a change turns off flattening grass, decals still draw.
        for (const char* name : {"g_detailScatterDecalList", "g_detailScatterDecalSortData"}) {
            for (int field = 0; field < 3; ++field) {
                BindingLayouts changed = all;
                BindingLayout& target = changed.layouts.back();
                if (field == 2) {
                    target.sets.at(1).slots.erase(name);
                } else {
                    BindingSlot& slot = target.sets.at(1).slots.at(name);
                    if (field == 0) ++slot.type;
                    else slot.stride += 16;
                }
                const std::string what = std::string(name) + (field == 0 ? " type" : field == 1 ? " stride" : " missing");
                ModuleSet set;
                std::string why;
                require(module_set_for(changed, target, &set, &why), "the other modules are still built: " + what + ": " + why);
                require(set.decals_off.empty(), "decals stay: " + what + ": " + set.decals_off);
                require(set.grass_off.find(name) != std::string::npos, "flattening is off, naming the slot: " + what + ": " + set.grass_off);
                require(set.starter(Module::Decal).data == starter_module(Module::Decal).data, "the plain decal module is served: " + what);
                if (field == 2) continue;
                const BindingCheck c = check_bindings(changed, 0, now.data(), now.size());
                require(c.ok && c.decals_ok, "particles and decals pass the late check: " + what + ": " + c.why + c.decals_why);
                require(!c.grass_ok && c.grass_why.find(name) != std::string::npos, "grass does not: " + what + ": " + c.grass_why);
            }
        }
        BindingLayouts changed = all;
        ++changed.layouts.back().sets.at(1).slots.at("g_pointLightList").stride;
        ModuleSet set;
        std::string why;
        require(!module_set_for(changed, changed.layouts.back(), &set, &why) && why.find("g_pointLightList") != std::string::npos,
                "a changed light slot still refuses every module: " + why);
        const BindingCheck c = check_bindings(changed, 0, now.data(), now.size());
        require(!c.ok && c.why.find("g_pointLightList") != std::string::npos, "and the late check: " + c.why);
    }

    // 7. Refusals of the data and of a module that binds a binding no slot names.
    {
        std::string why;
        Bytes m(starter_module(Module::Sprite).data, starter_module(Module::Sprite).data + starter_module(Module::Sprite).size);
        require(!move_bindings(&m, {{13, 14}}, {0, 1, 2, 3, 4, 9, 10, 17, 39, 40, 41, 42}, &why) && why.find("13") != std::string::npos,
                "a module binding a set-1 binding that is no slot is refused: " + why);
        std::ifstream jf(repo / "native/services/vfx/cook/bindings.json", std::ios::binary);
        const ojson valid = ojson::parse(std::string(std::istreambuf_iterator<char>(jf), {}));
        BindingLayouts out;
        for (const auto& mutate : std::vector<std::function<void(ojson&)>>{
                 [](ojson& d) { d["format"] = 2; },
                 [](ojson& d) { d["madeFor"] = "00000001"; },
                 [](ojson& d) { d["layouts"].clear(); },
                 [](ojson& d) { d["layouts"][0]["count"] = 0; },
                 [](ojson& d) { d["layouts"][0]["sets"].clear(); },
                 [](ojson& d) { d["layouts"][0]["sets"][1]["bindings"][0]["binding"] = d["layouts"][0]["count"]; },
                 [](ojson& d) { auto& b = d["layouts"][0]["sets"][1]["bindings"]; b.push_back(b[0]); },
                 [](ojson& d) { auto& b = d["layouts"][0]["sets"][1]["bindings"]; b[1]["name"] = b[0]["name"]; },
                 [](ojson& d) { d["layouts"][0]["sets"][0]["bindings"][0]["type"] = 256; },
                 [](ojson& d) { d["layouts"][0]["sets"][0]["bindings"][0]["stride"] = -1; },
                 [](ojson& d) { d["layouts"][0]["sets"][0]["bindings"][0].erase("binding"); },
                 [](ojson& d) { d["layouts"][0]["sets"][0].erase("layout"); },
                 [](ojson& d) { auto& sets = d["layouts"][0]["sets"]; sets.push_back(sets[0]); },
                 [](ojson& d) { d["layouts"][1]["sets"].erase(0); },
                 [](ojson& d) { for (auto& l : d["layouts"]) l["sets"].erase(0); },  // cannot omit set 0 everywhere
                 [](ojson& d) { for (auto& l : d["layouts"]) l["sets"][1]["bindings"].erase(0); },
                 [](ojson& d) { d["builds"][0]["exe"] = "x"; },
                 [](ojson& d) { d["builds"][0]["layout"] = "12345678"; },
                 [](ojson& d) { d["layouts"].push_back(d["layouts"][0]); }}) {
            ojson bad = valid;
            mutate(bad);
            require(!parse_binding_layouts(bad.dump(), &out, &why) && !why.empty() && out.layouts.empty(), "bad per-set data is refused: " + bad.dump());
        }
        require(!parse_binding_layouts("not json", &out, &why) && !why.empty(), "non-JSON is refused");
    }
    std::printf("bindings: %d checks passed\n", g_checks);
    return 0;
}
