// SPDX-License-Identifier: MIT
// kiln.playeranim's villager merge (villager.cpp) on the host, against the Python reference (tools/animcook/anicook/villagergraph.py;
// see run.sh, gen_villager_cases.py): every case's merged bytes, report and entered ids, byte for byte and field for field (the report's
// key order too), then what only the port has (the lab switch), and the time on the game's graphs when the cases hold them.
//   test_villager <cases dir>
// No game process, no Wine.
#include <chrono>
#include <cstdio>
#include <fstream>
#include <iterator>
#include <map>
#include <memory>
#include <string>

#include "blob.h"
#include "merge.h"
#include "nlohmann/json.hpp"
#include "states.h"
#include "typedb.h"
#include "villager.h"
#include "crafter_clip.h"
#include "../../villager_templates.h"
#include <set>

using namespace kpa;
using json = nlohmann::json;
using ojson = nlohmann::ordered_json;

namespace {

int g_failed = 0, g_passed = 0;

bool check(const std::string& name, bool ok, const std::string& detail = "") {
    (ok ? g_passed : g_failed)++;
    if (!ok) std::printf("FAIL %s%s%s\n", name.c_str(), detail.empty() ? "" : ": ", detail.c_str());
    return ok;
}
std::string slurp(const std::string& p) {
    std::ifstream f(p, std::ios::binary);
    return {std::istreambuf_iterator<char>(f), {}};
}
Bytes slurp_bytes(const std::string& p) {
    const std::string s = slurp(p);
    return Bytes(s.begin(), s.end());
}
std::string first_diff(const Bytes& a, const Bytes& b) {
    for (size_t i = 0; i < std::min(a.size(), b.size()); ++i)
        if (a[i] != b[i]) return "first difference at byte " + std::to_string(i) + " of " + std::to_string(a.size()) + "/" + std::to_string(b.size());
    return "sizes " + std::to_string(a.size()) + " and " + std::to_string(b.size());
}
std::string diff(const ojson& want, const ojson& got) {
    const json patch = json::diff(json::parse(want.dump()), json::parse(got.dump()));
    std::string s = patch.empty() ? "(same values, another key order)" : patch.dump();
    return s.size() > 1500 ? s.substr(0, 1500) + "..." : s;
}

std::map<std::string, std::unique_ptr<TypeDb>> g_types;
const TypeDb* types_of(const std::string& path) {
    auto& t = g_types[path];
    if (!t) {
        t = std::make_unique<TypeDb>();
        std::string why;
        if (!TypeDb::from_json(slurp(path), t.get(), &why)) {
            std::printf("FAIL types %s: %s\n", path.c_str(), why.c_str());
            ++g_failed;
            t.reset();
            return nullptr;
        }
    }
    return t.get();
}

// No game data required. One 40-frame clip in a 63-frame mask window, one
// moving hand, a stationary hip and default scale. A second rig adds a child.
void retarget_test(const TypeDb& types) {
    using namespace kpa::retarget;
    bool refused = false;
    try { Format missing{TypeDb{}}; } catch (const std::exception&) { refused = true; }
    check("refuse missing game type layouts",refused);
    const Format format(types);
    auto skeleton = [&](uint32_t n) {
        Bytes b(72+54*n);
        put(b,16,56u); put(b,20,n);
        put(b,24,48+4*n); put(b,28,n);
        put(b,48,n);
        put(b,64,8+6*n); put(b,68,n);
        for (uint32_t i = 0; i < n; ++i) {
            put(b,72+4*i,i);
            put(b,72+4*n+2*i,uint16_t(i-1));
            put(b,72+6*n+48*i,Q{0,0,0,1});
            if (i == 1) put(b,72+6*n+48*i+16,Q{0,1,0,0});
        }
        return Rig(format,b);
    };
    auto player = skeleton(102), target = skeleton(103);
    player.hash = 0xfc3f3c1de4e88993ULL;
    Mapping map(player,target);
    Bytes in(80);
    put(in,0,player.hash); put(in,8,.0001f); put(in,12,.0001f);
    put(in,20,28u); put(in,24,1u); put(in,28,52u);
    put(in,36,uint16_t(60)); put(in,38,uint16_t(40)); put(in,40,player.count);
    put(in,54,uint16_t(63)); put(in,56,uint16_t(1)); put(in,58,uint16_t(1)); put(in,60,uint16_t(1));
    append(in, (uint64_t{1} << 40) | 1);
    append(in,uint16_t(74));
    for (int i = 0; i < 2; ++i) {
        append(in,std::array<int16_t,4>{0,0,0,32767});
        append(in,uint64_t{0});
    }
    auto defaults = [&](int omit) {
        append(in,uint16_t(omit < 0 ? 102 : 101));
        for (uint16_t i = 0; i < 102; ++i)
            if (i != omit) append(in,i);
        in.resize((in.size()+7) & ~size_t(7));
    };
    defaults(74);
    append(in,std::array<int16_t,4>{1,0,10000,0});
    defaults(1);
    defaults(-1);
    in.resize((in.size()+31) & ~size_t(15));
    put(in,32,uint32_t((in.size()-80)/16));
    Bytes mask(8+8*player.count,0xff);
    put(mask,0,8u); put(mask,4,uint32_t(player.count));
    for (unsigned j = 0; j < player.count; ++j) {
        put(mask,8+j*8,uint8_t(j));
        put(mask,12+j*8,1.f);
    }
    auto weights = map.mask(mask);
    check("ignore bone index padding",get<uint32_t>(weights,8+8*102) == 102 && get<float>(weights,12+8*102) == 1.f);
    auto out = map.clip(format,in);
    check("retargeted header and hand", get<uint64_t>(out,0) == target.hash && get<uint16_t>(out,40) == 103 &&
          get<uint16_t>(out,88) == 74 && get<uint16_t>(out,122) == 102);
    for (size_t i : {0u,20u,32u,48u,80u,88u,122u}) {
        Bytes bad = in;
        bad[i] ^= 0xff;
        bool refused = false;
        try { map.clip(format,bad); } catch (const std::exception&) { refused = true; }
        check("invalid clip field at " + std::to_string(i),refused);
    }
}

void crafters(const std::string& dir, const TypeDb& types) {
    using namespace kc::villagercombat;
    auto read = [&](const Guid& g, uint32_t t, Bytes* data) {
        *data = slurp_bytes(dir + "/" + g.text() + "-" + std::to_string(t));
        return !data->empty();
    };
    auto save = [&](const std::string& name, const Bytes& b) {
        std::ofstream f(dir + "/" + name,std::ios::binary);
        f.write(reinterpret_cast<const char*>(b.data()),b.size());
        check("write " + name,bool(f));
    };
    auto combat = slurp_bytes(dir + "/combat");
    std::set<const Crafter*> done;
    for (auto& v : kVillagers) {
        if (!v.rig || !done.insert(v.rig).second) continue;
        Guid id, rig;
        Guid::parse(v.rig->graph,&id);
        Guid::parse(v.rig->hierarchy,&rig);
        Bytes game;
        check("crafter graph",read(id,fnv1a(kGraphType),&game));
        try {
            auto cooked = merge_crafter(combat,game,rig,types,read);
            check("combat assets",cooked.assets.size() > 200);
            bool missing = false;
            try {
                merge_crafter(combat,game,rig,types,[&](const Guid& g, uint32_t t, Bytes* b) {
                    return t != fnv1a(kSequences) && read(g,t,b);
                });
            } catch (const std::exception&) { missing = true; }
            check("absent clip notifies",missing);
            for (const auto& res : cooked.assets) save(res.id.text()+"-"+std::to_string(res.type),res.bytes);
            save(id.text(),cooked.graph);
            for (const char* bad : {kJointAnim,"keen::ModelHierarchyResource","keen::anim_graph::BoneMaskResource"}) {
                bool refused = false;
                try {
                    merge_crafter(combat,game,rig,types,[&](const Guid& g,uint32_t t,Bytes* data) {
                        if (t != fnv1a(bad)) return read(g,t,data);
                        data->assign(13,0xff);
                        return true;
                    });
                } catch (const std::exception&) { refused = true; }
                check(std::string(bad)+" truncated",refused);
            }
        } catch (const std::exception& e) {
            check(v.name,false,e.what());
        }
    }
    check("eight crafter graphs",done.size() == 8);
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 2) {
        std::fprintf(stderr, "usage: test_villager <cases dir>\n");
        return 2;
    }
    const std::string dir = argv[1];
    using namespace kc::villagercombat;
    for (const auto& v : kVillagers) {
        check("body read", requested(std::string("1 villager template(s) get a combat body: ") + v.id,v));
        check("clone base", requested(std::string("2 villager template(s) get a combat body: game:other, a:b/") + v.guid + "/companion/hammer",v));
        check("exact name", !requested(std::string("1 villager template(s) get a combat body: ") + v.id + "_other",v));
    }
    const ojson cases = ojson::parse(slurp(dir + "/villager-cases.json"));
    const TypeDb* bundled = nullptr;
    const Bytes* synth_v = nullptr;
    const Bytes* synth_p = nullptr;
    std::vector<std::unique_ptr<Bytes>> keep;
    for (const ojson& c : cases["cases"]) {
        const std::string name = c["name"].get<std::string>();
        const TypeDb* types = types_of(c["types"].get<std::string>());
        if (!types) continue;
        auto load = [&](const char* key) -> const Bytes* {
            if (c[key].is_null()) return nullptr;
            keep.push_back(std::make_unique<Bytes>(slurp_bytes(dir + "/" + c[key].get<std::string>())));
            return keep.back().get();
        };
        const Bytes* v = load("villager");
        const Bytes* p = load("player");
        const VillagerMergeResult r = merge_villager(v, p, *types);
        check("villager " + name + ": report", r.report == c["report"], diff(c["report"], r.report));
        if (c["merged"].is_null()) {
            check("villager " + name + ": no graph", !r.graph.has_value());
        } else {
            const Bytes want = slurp_bytes(dir + "/" + c["merged"].get<std::string>());
            check("villager " + name + ": bytes", r.graph && *r.graph == want, r.graph ? first_diff(want, *r.graph) : "no graph");
        }
        std::vector<uint32_t> entered;
        for (const auto& x : c["entered"]) entered.push_back(x.get<uint32_t>());
        check("villager " + name + ": entered ids", r.entered == entered, std::to_string(r.entered.size()) + " of " + std::to_string(entered.size()));
        if (name == "synthetic") bundled = types, synth_v = v, synth_p = p;
        if (name == "the game's graphs" && r.graph) {
            double best = 1e300;
            for (int i = 0; i < 3; ++i) best = std::min(best, merge_villager(v, p, *types).ms);
            std::printf("TIME villager merge, the game's graphs: %.1f ms wall (best of 3), %zu -> %zu bytes, %zu entered ids\n", best, v->size(), r.graph->size(),
                        r.entered.size());
        }
    }
    // mods' states with "villagers" on the combat merge's graph (merge.h, MergeGraph::Villagers), against playergraph.merge
    const ClipFactsFn facts = [](const std::string&) -> std::optional<ClipFacts> {
        ClipFacts f;
        f.hierarchy_hash = 0x1122334455667788ull, f.joint_count = 102, f.fps = 30, f.frame_count = 45, f.sequences = true;
        return f;
    };
    for (const ojson& c : cases["states"]) {
        const std::string name = "villager states, " + c["name"].get<std::string>();
        const TypeDb* types = types_of(c["types"].get<std::string>());
        if (!types) continue;
        const Bytes in = slurp_bytes(dir + "/" + c["graph"].get<std::string>());
        const std::vector<ModStates> mods = {load_bytes(c["text"].get<std::string>(), c["mod"].get<std::string>(), "both", "mod", "player-states.json")};
        const MergeResult r = merge(GraphSource{&in, {}}, *types, mods, facts, nullptr, MergeGraph::Villagers);
        check(name + ": report", r.report == c["report"], diff(c["report"], r.report));
        if (c["merged"].is_null()) {
            check(name + ": no graph", !r.graph.has_value());
            continue;
        }
        const Bytes want = slurp_bytes(dir + "/" + c["merged"].get<std::string>());
        check(name + ": bytes", r.graph && *r.graph == want, r.graph ? first_diff(want, *r.graph) : "no graph");
        std::vector<uint32_t> entered;
        for (const auto& x : c["entered"]) entered.push_back(x.get<uint32_t>());
        check(name + ": entered ids", r.graph && graph_entered_ids(*r.graph, *types) == entered);
    }
    if (bundled) retarget_test(*bundled);
    if (bundled && synth_v && synth_p) {
        // the lab switch: a field the merge writes taken as missing
        const VillagerMergeResult off = merge_villager(synth_v, synth_p, *bundled, "hierarchy");
        check("villager lab switch: off", !off.graph && off.report["graph"] == "off");
        check("villager lab switch: the reason names the field", off.report["reason"].get<std::string>().find("has no field hierarchy") != std::string::npos,
              off.report["reason"].dump());
        const VillagerMergeResult a = merge_villager(synth_v, synth_p, *bundled), b = merge_villager(synth_v, synth_p, *bundled);
        check("villager merge twice: the same bytes", a.graph && b.graph && *a.graph == *b.graph);
        check("villager node ids", villager_node_id("machine") == fnv1a(std::string_view("kiln.villager.machine")) &&
                                       villager_node_id("walkrun.a") == fnv1a(std::string_view("kiln.villager.walkrun.a")) &&
                                       villager_node_id("walkrun.b") == fnv1a(std::string_view("kiln.villager.walkrun.b")) &&
                                       villager_node_id("run.a") == fnv1a(std::string_view("kiln.villager.run.a")) &&
                                       villager_node_id("run.b") == fnv1a(std::string_view("kiln.villager.run.b")) &&
                                       villager_node_id("run.list") == fnv1a(std::string_view("kiln.villager.run.list")));
    } else {
        check("villager cases: the synthetic case is there", false);
    }
    if (bundled && std::ifstream(dir + "/combat")) crafters(dir,*bundled);
    std::printf("villager: %d passed, %d failed\n", g_passed, g_failed);
    return g_failed ? 1 : 0;
}
