// SPDX-License-Identifier: MIT
// See villager.h. The port of tools/animcook/anicook/villagergraph.py: the functions below carry the Python's names and follow its
// statements in order, including the order in which it raises, so that the same input gives the same bytes, the same report and the
// same reason. In short: the player's states of kTransplant (and the overlay machine) are copied with every node they reach, keeping
// their ids, into one nested machine under the villager's Main, entered on one list of their ids; Walk's SelectPoseByBool gets
// speed-driven Walk-to-Run-to-Sprint BlendSpace_1D inputs (on 0x251ea4f4), Run's SelectPoseByBool gets speed-driven Run-to-Sprint
// BlendSpace_1D inputs synced with Walk's, and Main/Run accepts Sprint too when absent; the graph's inputs, usedInputIds and
// syncNodes follow; the villager's own nodes stay byte for byte except Walk's selector, Run's selector and Main.
#include "villager.h"

#include <algorithm>
#include <chrono>
#include <iterator>
#include <map>
#include <set>
#include <unordered_map>
#include <unordered_set>

#include "merge.h"
#include "nodes.h"

namespace kpa {

using namespace nodes;
using ojson = nlohmann::ordered_json;

const VillagerStyle kVillagerStyles[5] = {{"unarmed", "Attack_Unarmed_FullBody"},
                                          {"swordAndShield", "Attack_Sword_Shield_FullBody"},
                                          {"greatsword", "Attack_Greatsword_FullBody"},
                                          {"hammer", "Attack_Hammer_FullBody"},
                                          {"dualDaggers", "Attack_Dual_Daggers_FullBody"}};

uint32_t villager_node_id(std::string_view role) { return fnv1a("kiln.villager." + std::string(role)); }

namespace {

constexpr const char* kMain = "Main";
constexpr const char* kWalk = "Walk";
constexpr const char* kRun = "Run";
constexpr const char* kPlayerSprintMachine = "SM_Locomotion_Sprint_FullBody";
constexpr const char* kPlayerSprintState = "Sprint_F_FullBody";
constexpr const char* kOverlay = "SM_Overlay";
constexpr const char* kMeleeMachine = "SM_Melee_Attack_FullBody";
constexpr const char* kName = "kiln.villager.Combat";
constexpr uint64_t kWeaponSetInput = 0x6287FE46u;
constexpr uint64_t kUnarmedWeaponSet = 0x72B9B21Eu;
constexpr uint64_t kSpeedInput = 0x251EA4F4u;
constexpr uint64_t kSprintInput = 0x25369C6Du;
constexpr double kWalkSpeed = 2.625;
constexpr double kRunSpeed = 4.5;
constexpr double kSprintSpeed = 6.75;
constexpr double kRunSpeedMultiplier = 1.125;
constexpr double kWalkRunInterp = 0.125;
// villagergraph.TRANSPLANT; the last is the tools' harvest swing (Mine holds SM_Mine_FullBody: the chop's states and the player's ore look, MineOre).
constexpr const char* const kTransplant[][2] = {{"SM_Idle_FullBody", "Idle_Combat_FullBody"}, {"SM_Main", "Melee_Attack_FullBody"},
                                                {"SM_Main", "Block_FullBody"},          {"SM_Main", "Hit_FullBody"},
                                                {"SM_Main", "Stun_FullBody"},           {"SM_Main", "Die_FullBody"},
                                                {"SM_Main", "Die_Idle_Fullbody"},       {"SM_Use_Tools_Items_FullBody", "Mine"}};
constexpr size_t kWrapperFrom = 1;
constexpr const char* const kRoles[] = {"machine", "global", "layer", "pose", "wrapper", "list", "walkrun.a", "walkrun.b", "run.a", "run.b", "run.list"};
constexpr const char* const kParams[] = {"floatParameters", "uintParameters", "intParameters", "boolParameters", "idParameters"};

std::string h(uint64_t x) { return hex8(x); }

// Every field the merge reads or writes beyond playergraph's, by type (villagergraph.USES).
void check_uses_villager(const TypeDb& types, const std::string& missing_field) {
    check_uses(types, missing_field);
    static const std::vector<std::pair<std::string, std::vector<const char*>>> u = {
        {kGraphType, {"hierarchy", "floatParameters", "uintParameters", "intParameters", "boolParameters", "idParameters"}},
        {"keen::anim_graph::AnimationSpeedController", {"useInputId", "rawValueController"}},
        {"keen::anim_graph::AnimationSpeedControllerRawValue", {"speedMultiplier", "exposeAsPin", "inputHash"}},
        {KPA_NODE "BoolOrMultipleNodeDefinition", {"id", "type", "entries"}},
        {KPA_NODE "BoolNegateNodeDefinition", {"id", "type", "input"}},
        {KPA_NODE "BoolParameterNodeDefinition", {"id", "type", "parameterHash"}},
        {KPA_NODE "SelectPoseByBoolNodeDefinition", {"id", "type", "inputA", "inputB", "selectA"}},
        {KPA_NODE "SampleAnimationClipNodeDefinition",
         {"animationDuration", "animation", "animationGenderAlternative", "animationHash", "animationGenderAlternativeHash", "hasSequences", "speedController"}},
        {KPA_NODE "BlendSpace_1DNodeDefinition",
         {"id", "type", "items", "useParameterInputPin", "parameterHash", "parameterPinInputHash", "loopMode", "additiveType",
          "additiveReferenceAnimation", "additiveReferenceAnimationGenderAlternative", "additiveReferenceAnimationHash",
          "additiveReferenceAnimationGenderAlternativeHash", "additiveReferenceFrame", "speedController", "eventBehaviour", "interpolationSpeed",
          "keepInputValueFixed", "circularInputValue", "allowDirectBlending", "loop", "animationContentAdditive", "preventFromRest"}},
        {KPA_NODE "BlendSpace_1DItemRuntime",
         {"mode", "parameterValue", "applySpeedMultiplier", "animationDuration", "animation", "animationGenderAlternative", "animationHash",
          "animationGenderAlternativeHash", "hasSequences", "inputId"}},
    };
    for (const auto& [tname, fields] : u) {
        const Type* t = types.get(tname);
        if (!t) off("the game's reflection has no " + tname);
        std::unordered_set<std::string_view> have;
        for (const Field* f : types.all_fields(t))
            if (f->name != missing_field) have.insert(f->name);
        std::string missing;
        for (const char* f : fields)
            if (!have.count(f)) missing += (missing.empty() ? "" : ", ") + std::string(f);
        if (!missing.empty()) off("the game's " + tname + " has no field " + missing + " (renamed?): the merge would lose it");
    }
}

// The game's usedInputIds: every IdParameterEqualsConstant value and IdParameterEqualsConstantList value, node by node.
std::vector<uint64_t> used_rule(const std::vector<const Value*>& nodes) {
    std::vector<uint64_t> out;
    for (const Value* v : nodes) {
        if (type_is(*v, "IdParameterEqualsConstant")) out.push_back(v->at("value").id());
        else if (type_is(*v, "IdParameterEqualsConstantList"))
            for (const Value& x : list_of(v->at("values")).items) out.push_back(x.id());
    }
    return out;
}
std::vector<uint64_t> ids_of(const Value& list) {
    std::vector<uint64_t> out;
    for (const Value& x : list_of(list).items) out.push_back(x.id());
    return out;
}

const std::vector<const char*>* refs_of_node(const Value& v) {
    const Value& t = v.at("type");
    return t.k == VK::Enum && t.name >= 0 ? refs_of(t.enum_name()) : t.k == VK::Str ? refs_of(t.s) : nullptr;
}

// The node ids a node holds (REFS), parent links left out, in field order.
std::vector<Id> refs(const Value& v) {
    std::vector<Id> out;
    const std::vector<const char*>* paths = refs_of_node(v);
    if (!paths) return out;
    const std::string kind = py_str(v.at("type"));
    for (const char* path : *paths) {
        if (parent_ref(kind, path)) continue;
        for (Id r : get_path(v, path))
            if (r) out.push_back(r);
    }
    return out;
}

// Rule 2: the ids reached from `roots` (parent links not followed); a reference to no node is MergeOff.
std::unordered_set<Id> closure(const Graph& g, const std::vector<Id>& roots) {
    std::unordered_set<Id> seen;
    std::vector<Id> todo = roots;
    while (!todo.empty()) {
        const Id nid = todo.back();
        todo.pop_back();
        if (seen.count(nid)) continue;
        const Value* v = g.node(nid);
        if (!v) off("the player's graph has no node " + h(nid));
        seen.insert(nid);
        for (Id r : refs(*v)) todo.push_back(r);
    }
    return seen;
}

// Rule 3: the state-input ids a condition enters on, in order.
void entry_ids_of(const Graph& g, const Value* cond, const std::string& where, std::vector<uint64_t>* out) {
    if (!cond) off(where + ": its entry has no condition");
    const std::string t = py_str(cond->at("type"));
    if (t == "IdParameterEqualsConstant" || t == "IdParameterEqualsConstantList") {
        const uint64_t input = cond->at("parameterHash").id();
        if (input != kStateInput) off(where + ": its entry compares input " + h(input) + ", not the state input");
        if (t == "IdParameterEqualsConstant") out->push_back(cond->at("value").id());
        else
            for (const Value& x : list_of(cond->at("values")).items) out->push_back(x.id());
        return;
    }
    if (t == "BoolOrMultiple") {
        for (const Value& e : list_of(cond->at("entries")).items) entry_ids_of(g, g.node(e.id()), where, out);
        return;
    }
    off(where + ": its entry is a " + t + ", not a compare of the state input");
}

template <class T>
T one(const std::vector<T>& found, const std::string& what) {
    if (found.size() != 1) off(what + ": " + (found.empty() ? std::string("not found") : std::to_string(found.size()) + " of them") + " in the game's graph");
    return found[0];
}

struct Picked {
    Value* state;
    Value* machine;
    const Value* entry;
};
struct BoolKey {
    bool negated = false;
    uint64_t param = 0;
    bool operator==(const BoolKey&) const = default;
};
struct GenderPose {
    Value* state;
    Value* pose;
    Value* sel;
    Value* ca;
    Value* cb;
    BoolKey key;
};
struct Loco {
    const Value* proto_bs;
    Value* walk_sel;
    const Value* walk_a;
    const Value* walk_b;
    Value* run_sel;
    const Value* run_a;
    const Value* run_b;
    const Value* sprint;
    bool a_female;          // inputA is taken while selectA holds: a plain gender bool (the female flag) puts the female clip on A
    size_t run_gt_idx;     // Main's global transition into Run, when it gets Sprint (else 0, unused)
    uint64_t run_entry_id;  // the id it enters on, when it gets Sprint (else 0, unused)
};
struct Found {
    Value* main;
    std::vector<Picked> picked;
    Value* overlay;
    Value* layer;
    Loco loco;
};

std::optional<BoolKey> bool_key(const Graph& g, Id nid) {
    const Value* v = g.node(nid);
    if (!v) return std::nullopt;
    if (type_is(*v, "BoolParameter")) return BoolKey{false, v->at("parameterHash").id()};
    if (type_is(*v, "BoolNegate")) {
        const Value* inner = g.node(v->at("input").id());
        if (inner && type_is(*inner, "BoolParameter")) return BoolKey{true, inner->at("parameterHash").id()};
    }
    return std::nullopt;
}

GenderPose gender_pose(const Graph& gv, const char* sname) {
    const std::string mname = kMain;
    const std::string where = std::string("the villager's state ") + kMain + "/" + sname;
    const auto [state, machine] = one(gv.states_named(sname, &mname), where);
    (void)machine;
    Value* pose = gv.node(state->at("poseResult").id());
    if (!pose || !type_is(*pose, "PoseResult")) off(where + ": its poseResult is not a PoseResult");
    Value* sel = gv.node(pose->at("input").id());
    if (!sel || !type_is(*sel, "SelectPoseByBool")) off(where + ": its pose is not a SelectPoseByBool");
    Value* ca = gv.node(sel->at("inputA").id());
    Value* cb = gv.node(sel->at("inputB").id());
    if (!ca || !type_is(*ca, "SampleAnimationClip") || !cb || !type_is(*cb, "SampleAnimationClip"))
        off(where + ": its SelectPoseByBool does not hold two SampleAnimationClips");
    const auto key = bool_key(gv, sel->at("selectA").id());
    if (!key) off(where + ": its SelectPoseByBool condition is not a bool parameter");
    return {state, pose, sel, ca, cb, *key};
}

const Value* sprint_clip(const Graph& gp) {
    const std::string mname = kPlayerSprintMachine;
    const std::string where = std::string("the player's state ") + kPlayerSprintMachine + "/" + kPlayerSprintState;
    const auto [state, machine] = one(gp.states_named(kPlayerSprintState, &mname), where);
    (void)machine;
    const Value* pose = gp.node(state->at("poseResult").id());
    if (!pose || !type_is(*pose, "PoseResult")) off(where + ": its poseResult is not a PoseResult");
    const Value* cur = gp.node(pose->at("input").id());
    for (int step = 0; step < 8; ++step) {
        if (!cur) off(where + ": its forward sprint clip is missing");
        const std::string t = py_str(cur->at("type"));
        if (t == "SampleAnimationClip") break;
        if (t == "BlendSpace_1D") {
            std::vector<const Value*> centers;
            for (const Value& it : list_of(cur->at("items")).items)
                if (text_is(it.at("mode"), "Advanced") && equal(it.at("parameterValue"), Value::real(0.0)) && it.at("inputId").id() != 0)
                    centers.push_back(&it);
            const Value* center = one(centers, where + ": its center BlendSpace_1D item");
            cur = gp.node(center->at("inputId").id());
        } else if (t == "SelectPoseByParameterId") {
            if (cur->at("parameterHash").id() != kWeaponSetInput) off(where + ": its SelectPoseByParameterId is not on the weapon set input");
            const Value& vals = list_of(cur->at("values"));
            const Value& poses = list_of(cur->at("inputPoses"));
            std::vector<Id> matches;
            for (size_t i = 0; i < vals.items.size() && i < poses.items.size(); ++i)
                if (vals.items[i].id() == kUnarmedWeaponSet) matches.push_back(poses.items[i].id());
            cur = gp.node(one(matches, where + ": its unarmed sprint clip"));
        } else {
            off(where + ": unexpected node " + t + " before its sprint clip");
        }
    }
    if (!cur || !type_is(*cur, "SampleAnimationClip")) off(where + ": its forward sprint clip was not found");
    if (text_is(cur->at("animation"), kZeroGuid) || text_is(cur->at("animationGenderAlternative"), kZeroGuid))
        off(where + ": its sprint clip lacks male or female animation");
    return cur;
}

// Rule 1.
Found find(Graph& gv, Graph& gp) {
    const Value &hv = gv.value->at("hierarchy"), &hp = gp.value->at("hierarchy");
    if (!equal(hv, hp)) off("the villager's graph is on skeleton " + py_str(hv) + ", the player's on " + py_str(hp));
    Found f{};
    {
        std::vector<Value*> mains;
        for (Value* m : gv.machines)
            if (text_is(m->at("debugName"), kMain) && m->at("parentStateMachineStateId").id() == 0) mains.push_back(m);
        f.main = one(mains, std::string("the villager's root machine ") + kMain);
    }
    for (const auto& tr : kTransplant) {
        const std::string mname = tr[0], sname = tr[1];
        const auto [state, machine] = one(gp.states_named(sname, &mname), "the player's state " + mname + "/" + sname);
        const Id sid = id_of(*state);
        const Value& gl = list_of(machine->at("globalTransitions"));
        const size_t n = static_cast<size_t>(std::max<int64_t>(0, sint_of(machine->at("numGlobalTransitions"))));
        const Value* first = nullptr;
        for (size_t i = 0; i < n && i < gl.items.size() && !first; ++i)
            if (gl.items[i].at("toState").id() == sid) first = &gl.items[i];
        if (!first) off("the player's state " + mname + "/" + sname + " has no global transition");
        f.picked.push_back({state, machine, first});
    }
    {
        std::vector<Value*> ov;
        for (Value* m : gp.machines)
            if (text_is(m->at("debugName"), kOverlay)) ov.push_back(m);
        f.overlay = one(ov, std::string("the player's machine ") + kOverlay);
    }
    {
        const Id mid = id_of(*f.main);
        std::vector<Value*> layers;
        for (Value* v : gv.nodes)
            if (type_is(*v, "LayerBlend") && v->at("base").id() == mid) layers.push_back(v);
        f.layer = one(layers, std::string("the villager's layer over ") + kMain);
        const Value& mode = f.layer->at("blendOptions").at("blendMode");
        if (!text_is(mode, "Additive")) off(std::string("the villager's layer over ") + kMain + " is " + py_str(mode) + ", not Additive");
    }
    Value* melee;
    {
        std::vector<Value*> mm;
        for (Value* m : gp.machines)
            if (text_is(m->at("debugName"), kMeleeMachine)) mm.push_back(m);
        melee = one(mm, std::string("the player's machine ") + kMeleeMachine);
    }
    for (const VillagerStyle& s : kVillagerStyles) {
        bool have = false;
        for (const Value& x : list_of(melee->at("states")).items) {
            const Value* st = gp.node(x.id());
            if (st && text_is(st->at("debugName"), s.state)) have = true;
        }
        if (!have) off(std::string("the player's machine ") + kMeleeMachine + " has no state " + s.state);
    }
    if (!gp.first.count("IdParameterEqualsConstantList") || !gp.first.count("PoseResult"))
        off("the player's graph has no IdParameterEqualsConstantList or PoseResult to copy");
    const auto bs_it = gv.first.find("BlendSpace_1D");
    if (bs_it == gv.first.end() || list_of(wrapped_value(*bs_it->second).at("items")).items.empty())
        off("the villager's graph has no BlendSpace_1D to copy");
    const GenderPose walk = gender_pose(gv, kWalk);
    const GenderPose run = gender_pose(gv, kRun);
    if (walk.key != run.key) off(std::string("the villager's ") + kMain + "/" + kWalk + " and " + kMain + "/" + kRun + " select gender differently");
    const Id wsid = id_of(*walk.sel), wpid = id_of(*walk.pose);
    for (const Value* v : gv.nodes) {
        if (id_of(*v) == wpid) continue;
        const std::vector<Id> rs = refs(*v);
        if (std::find(rs.begin(), rs.end(), wsid) != rs.end())
            off(std::string("the villager's ") + kMain + "/" + kWalk + " pose selector " + h(wsid) + " is shared");
    }
    const Id rsel_id = id_of(*run.sel), rpid = id_of(*run.pose);
    for (const Value* v : gv.nodes) {
        if (id_of(*v) == rpid) continue;
        const std::vector<Id> rs = refs(*v);
        if (std::find(rs.begin(), rs.end(), rsel_id) != rs.end())
            off(std::string("the villager's ") + kMain + "/" + kRun + " pose selector " + h(rsel_id) + " is shared");
    }
    if (wsid == rsel_id) off(std::string("the villager's ") + kMain + "/" + kWalk + " pose selector " + h(wsid) + " is shared");
    const Value* sprint = sprint_clip(gp);
    size_t run_gt_idx = 0;
    uint64_t run_entry_id = 0;
    if (!gv.compared.count(kSprintInput)) {  // Run's entry is read only when it gets Sprint: the game's own Sprint compare leaves it as it is
        const Id rsid = id_of(*run.state);
        const Value& mgl = list_of(f.main->at("globalTransitions"));
        const size_t mn = static_cast<size_t>(std::max<int64_t>(0, sint_of(f.main->at("numGlobalTransitions"))));
        std::vector<std::pair<size_t, const Value*>> run_gts;
        for (size_t i = 0; i < mn && i < mgl.items.size(); ++i)
            if (mgl.items[i].at("toState").id() == rsid) run_gts.emplace_back(i, &mgl.items[i]);
        const auto [gt_idx, run_gt] = one(run_gts, std::string("the villager's global transition to ") + kMain + "/" + kRun);
        const Value* run_cond = gv.node(run_gt->at("conditionNode").id());
        if (!run_cond || !type_is(*run_cond, "IdParameterEqualsConstant") || run_cond->at("parameterHash").id() != kStateInput)
            off(std::string("the villager's ") + kMain + "/" + kRun + ": its entry is not a compare of the state input");
        run_gt_idx = gt_idx;
        run_entry_id = run_cond->at("value").id();
    }
    f.loco = {&wrapped_value(*bs_it->second), walk.sel, walk.ca, walk.cb, run.sel, run.ca, run.cb, sprint, !walk.key.negated, run_gt_idx, run_entry_id};
    return f;
}

ojson new_report() {
    ojson r;
    r["format"] = 1;
    r["graph"] = "off";
    r["reason"] = nullptr;
    r["graphHash"] = std::string(16, '0');
    r["machine"] = nullptr;
    r["states"] = ojson::array();
    r["styles"] = ojson::array();
    r["entryIds"] = 0;
    r["nodesAdded"] = 0;
    r["copies"] = 0;
    ojson in = ojson::object();
    for (const char* p : kParams) in[p] = 0;
    r["inputs"] = std::move(in);
    r["usedInputIds"] = 0;
    r["syncNodes"] = {{"added", 0}, {"dropped", 0}};
    r["genderAlternatives"] = 0;
    r["bytes"] = {{"before", nullptr}, {"after", nullptr}};
    return r;
}

// A copy of a decoded node with the named fields replaced, wrapped (playergraph._copy_of).
Value copy_of(std::string_view kind, const Value& node, std::initializer_list<std::pair<const char*, Value>> fields) {
    Value v = node;
    for (const auto& [k, x] : fields) v.set(k, x);
    return wrap(kind, std::move(v));
}

Value clip_item(const Value& proto_item, double speed, bool apply_speed, const Value& clip) {
    Value it = proto_item;
    it.set("mode", Value::text("Regular"));
    it.set("parameterValue", Value::real(speed));
    it.set("applySpeedMultiplier", Value::boolean(apply_speed));
    it.set("animationDuration", clip.at("animationDuration"));
    it.set("animation", clip.at("animation"));
    it.set("animationGenderAlternative", clip.at("animationGenderAlternative"));
    it.set("animationHash", clip.at("animationHash"));
    it.set("animationGenderAlternativeHash", clip.at("animationGenderAlternativeHash"));
    it.set("hasSequences", clip.at("hasSequences"));
    it.set("inputId", Value::hk(0));
    return it;
}

Value sprint_item(const Value& proto_item, double speed, const Value& sprint, bool female) {
    Value it = proto_item;
    it.set("mode", Value::text("Regular"));
    it.set("parameterValue", Value::real(speed));
    it.set("applySpeedMultiplier", Value::boolean(false));
    it.set("animationDuration", sprint.at("animationDuration"));
    it.set("animation", sprint.at(female ? "animationGenderAlternative" : "animation"));
    it.set("animationGenderAlternative", Value::guid(Guid{}));
    it.set("animationHash", sprint.at(female ? "animationGenderAlternativeHash" : "animationHash"));
    it.set("animationGenderAlternativeHash", Value::hk(0));
    it.set("hasSequences", sprint.at("hasSequences"));
    it.set("inputId", Value::hk(0));
    return it;
}

Value make_loco_blend(const Value& proto_bs, Id nid, const Value& proto_speed, Value items) {
    Value sc = proto_speed;
    sc.set("useInputId", Value::boolean(false));
    Value& raw = sc.at("rawValueController");
    raw.set("speedMultiplier", Value::real(kRunSpeedMultiplier));
    raw.set("exposeAsPin", Value::boolean(false));
    raw.set("inputHash", Value::hk(0));
    return copy_of("BlendSpace_1D", proto_bs,
                   {{"id", Value::hk(nid)},
                    {"items", std::move(items)},
                    {"useParameterInputPin", Value::boolean(false)},
                    {"parameterHash", Value::hk(kSpeedInput)},
                    {"parameterPinInputHash", Value::hk(0)},
                    {"loopMode", Value::text("Auto")},
                    {"additiveType", Value::text("None")},
                    {"additiveReferenceAnimation", Value::guid(Guid{})},
                    {"additiveReferenceAnimationGenderAlternative", Value::guid(Guid{})},
                    {"additiveReferenceAnimationHash", Value::hk(0)},
                    {"additiveReferenceAnimationGenderAlternativeHash", Value::hk(0)},
                    {"additiveReferenceFrame", Value::integer(0)},
                    {"speedController", std::move(sc)},
                    {"eventBehaviour", Value::text("SendHigherPriorityEvents")},
                    {"interpolationSpeed", Value::real(kWalkRunInterp)},
                    {"keepInputValueFixed", Value::boolean(false)},
                    {"circularInputValue", Value::boolean(false)},
                    {"allowDirectBlending", Value::boolean(false)},
                    {"loop", Value::boolean(true)},
                    {"animationContentAdditive", Value::boolean(false)},
                    {"preventFromRest", Value::boolean(false)}});
}

void validate_villager(const TypeDb& types, const Value& pristine, const Value& player, const Value& merged, const std::unordered_set<Id>& copies,
                       const std::unordered_set<Id>& kiln, Id main_id, const std::unordered_map<Id, std::string>& changed_parents, Id walk_sel_id,
                       Id run_sel_id, std::optional<size_t> run_gt_idx) {
    const std::vector<Value>& wrapped = list_of(merged.at("nodeDefinitions")).items;
    std::vector<const Value*> nodes;
    for (const Value& w : wrapped) nodes.push_back(&wrapped_value(w));
    std::unordered_map<Id, size_t> pos;
    for (size_t i = 0; i < nodes.size(); ++i) {
        const Id nid = id_of(*nodes[i]);
        if (!pos.emplace(nid, i).second) off("node id " + h(nid) + " twice");
    }
    std::unordered_set<Id> gtn;
    for (const Value* v : nodes)
        if (type_is(*v, "StateMachine")) {
            const Id x = v->at("globalTransitionNodeId").id();
            if (pos.count(x) || gtn.count(x)) off("machine " + py_str(v->at("debugName")) + ": globalTransitionNodeId " + h(x) + " is not unique");
            gtn.insert(x);
        }
    for (size_t i = 0; i < nodes.size(); ++i) {
        const Value& v = *nodes[i];
        const std::vector<const char*>* paths = refs_of_node(v);
        if (!paths) continue;
        const std::string kind = py_str(v.at("type"));
        for (const char* path : *paths)
            for (Id r : get_path(v, path)) {
                if (r == 0) continue;
                const auto it = pos.find(r);
                if (it == pos.end()) off(kind + " " + h(id_of(v)) + ": " + path + " = " + h(r) + " is no node");
                if (it->second >= i && !parent_ref(kind, path)) off(kind + " " + h(id_of(v)) + ": " + path + " points forward");
            }
    }
    for (const char* f : kHeaderRefs) {
        const Id r = merged.at(f).id();
        if (r && !pos.count(r)) off(std::string(f) + " = " + h(r) + " is no node");
    }
    for (const Value& s : list_of(merged.at("syncNodes")).items)
        for (const char* f : {"node1", "node2"}) {
            const Id r = s.at(f).id();
            if (r && !pos.count(r)) off(std::string("syncNodes: ") + f + " = " + h(r) + " is no node");
        }
    const Type* gtt = types.get(kGtType);
    if (!gtt) throw PyError("TypeError", "'NoneType' object is not subscriptable");
    const Bytes zeros(gtt->size, 0);
    const Value blank = Decoder(types).decode(gtt, zeros);
    for (const Value* v : nodes) {
        if (!type_is(*v, "StateMachine")) continue;
        const int64_t n = sint_of(v->at("numGlobalTransitions"));
        const Value& g = list_of(v->at("globalTransitions"));
        if (n > static_cast<int64_t>(kMaxGlobal) || g.items.size() != kMaxGlobal)
            off("machine " + py_str(v->at("debugName")) + ": " + std::to_string(n) + " global transitions, the game holds " + std::to_string(kMaxGlobal));
        const size_t lim = static_cast<size_t>(std::max<int64_t>(n, 0));
        bool bad = false;
        for (size_t i = 0; i < lim && i < g.items.size() && !bad; ++i) bad = g.items[i].at("toState").id() == 0;
        for (size_t i = lim; i < g.items.size() && !bad; ++i) bad = !equal(g.items[i], blank);
        if (bad) off("machine " + py_str(v->at("debugName")) + ": numGlobalTransitions " + std::to_string(n) + " does not match its entries");
    }
    // the villager's nodes: all there, in order, equal except Walk/Run's SelectPoseByBool (inputA/inputB) and Main (states/globalTransitions)
    const std::vector<Value>& before = list_of(pristine.at("nodeDefinitions")).items;
    std::vector<const Value*> by_pos;
    for (const Value& w : wrapped) {
        const Id nid = id_of(wrapped_value(w));
        if (!copies.count(nid) && !kiln.count(nid)) by_pos.push_back(&w);
    }
    if (by_pos.size() != before.size())
        off(std::to_string(before.size()) + " nodes in the villager's graph, " + std::to_string(by_pos.size()) + " of them after the merge");
    for (size_t i = 0; i < before.size(); ++i) {
        const Value &a = before[i], &b = *by_pos[i];
        const Value &va = wrapped_value(a), &vb = wrapped_value(b);
        const Id nid = id_of(va);
        if (wrapped_type(a) != wrapped_type(b) || nid != id_of(vb)) off("node " + h(nid) + " moved or changed its type");
        if (equal(va, vb)) continue;
        if (nid == walk_sel_id || nid == run_sel_id) {
            const char* sname = nid == walk_sel_id ? kWalk : kRun;
            const char* role_a = nid == walk_sel_id ? "walkrun.a" : "run.a";
            const char* role_b = nid == walk_sel_id ? "walkrun.b" : "run.b";
            for (size_t f = 0; f < va.names().size(); ++f) {
                const std::string_view name = va.names()[f];
                if (name == "inputA" || name == "inputB") continue;
                if (!equal(va.items[f], vb.at(name)))
                    off(std::string("the villager's ") + kMain + "/" + sname + ": " + std::string(name) + " changed");
            }
            if (!equal(vb.at("inputA"), Value::hk(villager_node_id(role_a))) || !equal(vb.at("inputB"), Value::hk(villager_node_id(role_b))))
                off(std::string("the villager's ") + kMain + "/" + sname + ": its BlendSpace_1D inputs do not match Kiln's");
            continue;
        }
        if (nid != main_id) off("the villager's " + type_text(va) + " " + h(nid) + " changed");
        for (size_t f = 0; f < va.names().size(); ++f) {
            const std::string_view name = va.names()[f];
            if (name == "states" || name == "globalTransitions" || name == "numGlobalTransitions") continue;
            if (!equal(va.items[f], vb.at(name))) off(std::string("the villager's ") + kMain + ": " + std::string(name) + " changed");
        }
        const int64_t n = sint_of(va.at("numGlobalTransitions"));
        const Value &sa = list_of(va.at("states")), &sb = list_of(vb.at("states"));
        bool same = sb.items.size() >= sa.items.size();
        for (size_t k = 0; same && k < sa.items.size(); ++k) same = equal(sb.items[k], sa.items[k]);
        const Value &ga = list_of(va.at("globalTransitions")), &gb = list_of(vb.at("globalTransitions"));
        const size_t lim = static_cast<size_t>(std::max<int64_t>(n, 0));
        const size_t la = std::min(lim, ga.items.size()), lb = std::min(lim, gb.items.size());
        same = same && la == lb;
        for (size_t k = 0; same && k < la; ++k) {
            if (run_gt_idx && k == *run_gt_idx) {
                const Value &ea = ga.items[k], &eb = gb.items[k];
                for (size_t f = 0; same && f < ea.names().size(); ++f) {
                    const std::string_view name = ea.names()[f];
                    if (name == "conditionNode") continue;
                    same = equal(ea.items[f], eb.at(name));
                }
                same = same && equal(eb.at("conditionNode"), Value::hk(villager_node_id("run.list")));
            } else {
                same = equal(ga.items[k], gb.items[k]);
            }
        }
        if (!same || sint_of(vb.at("numGlobalTransitions")) < n) off(std::string("the villager's ") + kMain + ": its own states or global transitions changed");
    }
    // the copies: the player's nodes, equal but the parent links set
    std::unordered_map<Id, const Value*> theirs;
    for (const Value& w : list_of(player.at("nodeDefinitions")).items) theirs[id_of(wrapped_value(w))] = &w;
    for (const Value& w : wrapped) {
        const Id nid = id_of(wrapped_value(w));
        if (!copies.count(nid)) continue;
        const auto it = theirs.find(nid);
        if (it == theirs.end() || wrapped_type(*it->second) != wrapped_type(w)) off("copy " + h(nid) + " is no node of the player's graph");
        const Value &p = wrapped_value(*it->second), &n = wrapped_value(w);
        const auto ch = changed_parents.find(nid);
        const std::string field = ch == changed_parents.end() ? std::string() : ch->second;
        for (size_t f = 0; f < p.names().size(); ++f) {
            const std::string_view name = p.names()[f];
            if (name != field && !equal(p.items[f], n.at(name))) off("copy " + type_text(p) + " " + h(nid) + ": " + std::string(name) + " differs from the player's");
        }
        const std::set<std::string_view> kp(p.names().begin(), p.names().end()), kn(n.names().begin(), n.names().end());
        if (kp != kn) off("copy " + type_text(p) + " " + h(nid) + ": its fields differ from the player's");
    }
    for (size_t f = 0; f < pristine.names().size(); ++f) {
        const std::string_view name = pristine.names()[f];
        bool skip = name == "nodeDefinitions" || name == "usedInputIds" || name == "syncNodes";
        for (const char* p : kParams) skip = skip || name == p;
        if (skip) continue;
        if (!equal(pristine.items[f], merged.at(name))) off("the graph's " + std::string(name) + " changed");
    }
    std::vector<const char*> grown = {"usedInputIds", "syncNodes"};
    grown.insert(grown.end(), std::begin(kParams), std::end(kParams));
    for (const char* f : grown) {
        const bool sync = std::string_view(f) == "syncNodes";
        const Value &a = sync ? list_of(pristine.at(f)) : list_of(pristine.at(f).at("parameterIds")), &b = sync ? list_of(merged.at(f)) : list_of(merged.at(f).at("parameterIds"));
        bool same = b.items.size() >= a.items.size();
        for (size_t k = 0; same && k < a.items.size(); ++k) same = equal(b.items[k], a.items[k]);
        if (!same) off(std::string(f) + " lost or reordered entries");
    }
    if (ids_of(merged.at("usedInputIds").at("parameterIds")) != used_rule(nodes)) off("usedInputIds do not follow the game's rule after the merge");
    for (const Value& w : wrapped) {
        const Value& v = wrapped_value(w);
        const Id nid = id_of(v);
        if (kiln.count(nid) || nid == main_id || nid == walk_sel_id || nid == run_sel_id)
            check_shape(types, types.get(wrapped_type(w)), v, type_text(v) + " " + h(nid));
    }
    const Type* sync_t = types.get(KPA_NODE "SyncNodesItem_Runtime");
    for (const Value& s : list_of(merged.at("syncNodes")).items) check_shape(types, sync_t, s, "syncNodes");
    std::vector<const char*> lists = {"usedInputIds"};
    lists.insert(lists.end(), std::begin(kParams), std::end(kParams));
    for (const char* f : lists) check_shape(types, types.get(KPA_NODE "ParameterList"), merged.at(f), f);
}

class VillagerMerger {
public:
    VillagerMerger(const TypeDb& types, const std::string& missing_field) : types_(types), missing_(missing_field) {}

    VillagerMergeResult run(const Bytes* vraw, const Bytes* praw) {
        const auto t0 = std::chrono::steady_clock::now();
        report_ = new_report();
        VillagerMergeResult r;
        auto done = [&](const char* graph, const std::optional<std::string>& reason, std::optional<size_t> before, std::optional<Bytes> out) {
            finish(graph, reason, before, out);
            r.report = std::move(report_);
            if (out) r.graph = std::move(out);
            r.ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
            return std::move(r);
        };
        if (!vraw) return done("off", "the villager's graph is not there", std::nullopt, std::nullopt);
        if (!praw) return done("off", "the player's graph is not there", vraw->size(), std::nullopt);
        try {
            const Type* gt = types_.get(kGraphType);
            if (!gt) off(std::string("the reflection has no ") + kGraphType);
            check_uses_villager(types_, missing_);
            const Decoder dec(types_, kMaxArray);
            const Encoder enc(types_);
            Value value = dec.decode(gt, vraw->data(), vraw->size(), 0, kGraphType);
            if (enc.encode(gt, value, kGraphType) != *vraw) off("the villager's graph does not encode back to its own bytes with this reflection");
            Value player = dec.decode(gt, praw->data(), praw->size(), 0, kGraphType);
            if (enc.encode(gt, player, kGraphType) != *praw) off("the player's graph does not encode back to its own bytes with this reflection");
            const Value pristine = value;  // the Python decodes the same bytes again: the same value
            Graph gv(value), gp(player);
            if (ids_of(value.at("usedInputIds").at("parameterIds")) != used_rule(std::vector<const Value*>(gv.nodes.begin(), gv.nodes.end())))
                off("the villager's usedInputIds do not follow the game's rule (every id compare, node by node)");
            Found f = find(gv, gp);
            const Id main_id = id_of(*f.main);
            const Id walk_sel_id = id_of(*f.loco.walk_sel);
            const Id run_sel_id = id_of(*f.loco.run_sel);
            std::unordered_set<Id> copies, kiln;
            std::unordered_map<Id, std::string> changed;
            std::optional<size_t> run_gt_idx;
            build(gv, gp, f, &copies, &kiln, &changed, &run_gt_idx);
            validate_villager(types_, pristine, player, value, copies, kiln, main_id, changed, walk_sel_id, run_sel_id, run_gt_idx);
            Bytes merged = enc.encode(gt, value, kGraphType);
            const Value back = dec.decode(gt, merged.data(), merged.size(), 0, kGraphType);
            if (!equal(back, value) || enc.encode(gt, back, kGraphType) != merged) off("the merged graph does not decode to itself");
            std::set<uint32_t> entered;
            for (uint64_t x : ids_of(value.at("usedInputIds").at("parameterIds"))) entered.insert(static_cast<uint32_t>(x));
            r.entered.assign(entered.begin(), entered.end());
            return done("merged", std::nullopt, vraw->size(), std::move(merged));
        } catch (const PyError& e) {
            r.entered.clear();
            return done("off", e.type == "MergeOff" ? e.text : e.type + ": " + e.text, vraw->size(), std::nullopt);
        } catch (const std::exception& e) {
            r.entered.clear();
            return done("off", std::string("internal: ") + e.what(), vraw->size(), std::nullopt);
        }
    }

private:
    void finish(const char* graph, const std::optional<std::string>& reason, std::optional<size_t> before, const std::optional<Bytes>& out) {
        const bool merged = std::string_view(graph) == "merged";
        report_["graph"] = graph;
        report_["reason"] = reason ? ojson(*reason) : ojson(nullptr);
        if (!merged) {
            const ojson fresh = new_report();
            for (const char* k : {"machine", "states", "styles", "entryIds", "nodesAdded", "copies", "inputs", "usedInputIds", "syncNodes", "genderAlternatives"})
                report_[k] = fresh[k];
        }
        report_["graphHash"] = merged && out ? graph_hash(*out) : std::string(16, '0');
        report_["bytes"] = {{"before", before ? ojson(*before) : ojson(nullptr)}, {"after", merged && out ? ojson(out->size()) : ojson(nullptr)}};
    }

    // Rules 2 to 6 on gv's value.
    void build(Graph& gv, Graph& gp, Found& f, std::unordered_set<Id>* copies, std::unordered_set<Id>* kiln, std::unordered_map<Id, std::string>* changed,
               std::optional<size_t>* run_gt_idx) {
        std::map<std::string, Id> ids;
        std::unordered_set<Id> all_kiln;
        for (const char* r : kRoles) {
            ids[r] = villager_node_id(r);
            all_kiln.insert(ids[r]);
        }
        if (all_kiln.size() != std::size(kRoles)) off("Kiln's node ids collide");
        const bool add_sprint = !gv.compared.count(kSprintInput);
        for (const char* r : kRoles)
            if (std::string_view(r) != "run.list" || add_sprint) kiln->insert(ids[r]);
        // rule 2
        std::vector<Id> roots;
        for (const Picked& p : f.picked) {
            roots.push_back(id_of(*p.state));
            roots.push_back(p.entry->at("conditionNode").id());
        }
        roots.push_back(id_of(*f.overlay));
        const std::unordered_set<Id> reached = closure(gp, roots);
        std::vector<const Value*> order;
        std::vector<size_t> order_pos;
        for (size_t i = 0; i < gp.nodes.size(); ++i)
            if (reached.count(id_of(*gp.nodes[i]))) order.push_back(gp.nodes[i]), order_pos.push_back(i);
        for (const Value* v : order) copies->insert(id_of(*v));
        const std::unordered_set<Id>& taken = gv.ids;
        for (const Value* v : order) {
            const Id nid = id_of(*v);
            if (taken.count(nid) || all_kiln.count(nid)) off("the player's " + type_text(*v) + " " + h(nid) + " has an id the villager's graph or Kiln's nodes use");
            if (type_is(*v, "StateMachine")) {
                const Id x = v->at("globalTransitionNodeId").id();
                if (taken.count(x) || all_kiln.count(x) || copies->count(x))
                    off("the player's machine " + py_str(v->at("debugName")) + ": its globalTransitionNodeId " + h(x) + " is taken");
            }
        }
        for (const char* r : kRoles)
            if (taken.count(ids[r])) off(std::string("Kiln's node kiln.villager.") + r + " " + h(ids[r]) + ": the id is taken in the villager's graph");
        std::vector<uint64_t> entry_ids;
        for (const Picked& p : f.picked) {
            std::vector<uint64_t> got;
            entry_ids_of(gp, gp.node(p.entry->at("conditionNode").id()),
                         "the player's state " + py_str(p.machine->at("debugName")) + "/" + py_str(p.state->at("debugName")), &got);
            for (uint64_t x : got)
                if (std::find(entry_ids.begin(), entry_ids.end(), x) == entry_ids.end()) entry_ids.push_back(x);
        }
        for (uint64_t x : entry_ids)
            if (gv.compared.count(x)) off("the villager's graph already enters a state on " + h(x));
        std::vector<Value> block;
        block.reserve(order.size() + 6);
        for (size_t i : order_pos) block.push_back((*gp.wrapped)[i]);
        std::unordered_map<Id, Value*> mine;
        for (Value& w : block) mine[id_of(wrapped_value(w))] = &wrapped_value(w);
        for (const Picked& p : f.picked) {
            mine.at(id_of(*p.state))->set("parentStateMachineId", Value::hk(ids["machine"]));
            (*changed)[id_of(*p.state)] = "parentStateMachineId";
        }
        mine.at(id_of(*f.overlay))->set("parentStateMachineStateId", Value::hk(ids["wrapper"]));
        (*changed)[id_of(*f.overlay)] = "parentStateMachineStateId";
        // rule 3
        const Type* gtt = types_.get(kGtType);
        if (!gtt) throw PyError("TypeError", "'NoneType' object is not subscriptable");
        const Bytes zeros(gtt->size, 0);
        const Value blank = Decoder(types_).decode(gtt, zeros);
        std::vector<Id> sids;
        for (const Picked& p : f.picked) sids.push_back(id_of(*p.state));
        Value gts = Value::list();
        for (const Picked& p : f.picked) gts.items.push_back(*p.entry);
        const size_t ngts = gts.items.size();
        while (gts.items.size() < kMaxGlobal) gts.items.push_back(blank);
        Value ref = f.main->at("transitionRefInfo");
        ref.set("fromState", Value::list());
        ref.set("toState", Value::list());
        ref.set("duration", Value::list());
        Value states = Value::list();
        states.items.push_back(Value::hk(sids[0]));
        for (Id x : sids) states.items.push_back(Value::hk(x));
        Value machine = copy_of("StateMachine", *f.main,
                                {{"id", Value::hk(ids["machine"])},
                                 {"states", std::move(states)},
                                 {"transitions", Value::list()},
                                 {"transitionRefInfo", std::move(ref)},
                                 {"entryState", Value::hk(sids[0])},
                                 {"parentStateMachineStateId", Value::hk(ids["wrapper"])},
                                 {"globalTransitions", std::move(gts)},
                                 {"numGlobalTransitions", Value::integer(ngts)},
                                 {"globalTransitionNodeId", Value::hk(ids["global"])},
                                 {"debugName", Value::text(kName)}});
        Value lb = copy_of("LayerBlend", *f.layer, {{"id", Value::hk(ids["layer"])}, {"base", Value::hk(ids["machine"])}, {"layer", Value::hk(id_of(*f.overlay))}});
        Value pose = copy_of("PoseResult", wrapped_value(*gp.first.at("PoseResult")), {{"id", Value::hk(ids["pose"])}, {"input", Value::hk(ids["layer"])}});
        const Picked& wp = f.picked[kWrapperFrom];
        Value wgt = *wp.entry;
        wgt.set("toState", Value::hk(ids["wrapper"]));
        wgt.set("conditionNode", Value::hk(ids["list"]));
        Value wrapper = copy_of("StateMachineState", *wp.state,
                                {{"id", Value::hk(ids["wrapper"])},
                                 {"debugName", Value::text(kName)},
                                 {"poseResult", Value::hk(ids["pose"])},
                                 {"parentStateMachineId", Value::hk(id_of(*f.main))},
                                 {"retriggerBlendDuration", wgt.at("duration")},
                                 {"restartOnRetrigger", Value::boolean(false)}});
        auto make_list = [&](Id nid, const std::vector<uint64_t>& vals) {
            Value lst = *gp.first.at("IdParameterEqualsConstantList");  // playergraph.StateEntry.new_list
            Value& c = wrapped_value(lst);
            c.set("id", Value::hk(nid));
            c.set("parameterHash", Value::hk(kStateInput));
            c.set("parameterId", Value::hk(kStateInput));
            Value values = Value::list();
            for (uint64_t x : vals) values.items.push_back(Value::hk(x));
            c.set("values", std::move(values));
            c.set("ignoreForAnimationSequences", Value::boolean(false));
            return lst;
        };
        Value lst = make_list(ids["list"], entry_ids);
        block.push_back(std::move(machine));
        block.push_back(std::move(lb));
        block.push_back(std::move(pose));
        block.push_back(std::move(wrapper));
        block.push_back(std::move(lst));
        const Value& proto_item = list_of(f.loco.proto_bs->at("items")).items.at(0);
        auto items_of = [](std::initializer_list<Value> xs) {
            Value v = Value::list();
            for (const Value& x : xs) v.items.push_back(x);
            return v;
        };
        Value walkrun_a = make_loco_blend(
            *f.loco.proto_bs, ids["walkrun.a"], f.loco.walk_a->at("speedController"),
            items_of({clip_item(proto_item, kWalkSpeed, false, *f.loco.walk_a), clip_item(proto_item, kRunSpeed, true, *f.loco.run_a),
                      sprint_item(proto_item, kSprintSpeed, *f.loco.sprint, f.loco.a_female)}));
        Value walkrun_b = make_loco_blend(
            *f.loco.proto_bs, ids["walkrun.b"], f.loco.walk_b->at("speedController"),
            items_of({clip_item(proto_item, kWalkSpeed, false, *f.loco.walk_b), clip_item(proto_item, kRunSpeed, true, *f.loco.run_b),
                      sprint_item(proto_item, kSprintSpeed, *f.loco.sprint, !f.loco.a_female)}));
        f.loco.walk_sel->set("inputA", Value::hk(ids["walkrun.a"]));
        f.loco.walk_sel->set("inputB", Value::hk(ids["walkrun.b"]));
        Value run_a = make_loco_blend(
            *f.loco.proto_bs, ids["run.a"], f.loco.run_a->at("speedController"),
            items_of({clip_item(proto_item, kRunSpeed, true, *f.loco.run_a), sprint_item(proto_item, kSprintSpeed, *f.loco.sprint, f.loco.a_female)}));
        Value run_b = make_loco_blend(
            *f.loco.proto_bs, ids["run.b"], f.loco.run_b->at("speedController"),
            items_of({clip_item(proto_item, kRunSpeed, true, *f.loco.run_b), sprint_item(proto_item, kSprintSpeed, *f.loco.sprint, !f.loco.a_female)}));
        f.loco.run_sel->set("inputA", Value::hk(ids["run.a"]));
        f.loco.run_sel->set("inputB", Value::hk(ids["run.b"]));
        run_gt_idx->reset();
        if (add_sprint) {
            Value run_lst = make_list(ids["run.list"], {f.loco.run_entry_id, kSprintInput});
            block.push_back(std::move(run_lst));
            *run_gt_idx = f.loco.run_gt_idx;
            list_of(f.main->at("globalTransitions")).items.at(f.loco.run_gt_idx).set("conditionNode", Value::hk(ids["run.list"]));
        }
        // rule 4
        const int64_t num = sint_of(f.main->at("numGlobalTransitions"));
        if (num + 1 > static_cast<int64_t>(kMaxGlobal))
            off(std::string("the villager's ") + kMain + " has no room for a global transition (" + std::to_string(num) + " of " + std::to_string(kMaxGlobal) + ")");
        list_of(f.main->at("states")).items.push_back(Value::hk(ids["wrapper"]));
        list_of(f.main->at("globalTransitions")).items.at(static_cast<size_t>(num)) = std::move(wgt);
        f.main->set("numGlobalTransitions", Value::integer(static_cast<uint64_t>(num + 1)));
        // rule 5
        const Id main_id = id_of(*f.main);
        const Id walk_sel_id = id_of(*f.loco.walk_sel);
        const Id run_sel_id = id_of(*f.loco.run_sel);
        const size_t nblock = block.size();
        std::vector<Value> merged;
        merged.reserve(gv.wrapped->size() + nblock + 4);
        for (Value& n : *gv.wrapped) {
            const Id nid = id_of(wrapped_value(n));
            if (nid == walk_sel_id) {
                merged.push_back(std::move(walkrun_a));
                merged.push_back(std::move(walkrun_b));
            }
            if (nid == run_sel_id) {
                merged.push_back(std::move(run_a));
                merged.push_back(std::move(run_b));
            }
            if (nid == main_id)
                for (Value& x : block) merged.push_back(std::move(x));
            merged.push_back(std::move(n));
        }
        *gv.wrapped = std::move(merged);  // gv's node pointers are stale from here on
        // rule 6
        Value& root = *gv.value;
        const Value& proot = *gp.value;
        for (const char* p : kParams) {
            std::unordered_set<uint64_t> have;
            for (const Value& x : list_of(root.at(p).at("parameterIds")).items) have.insert(x.id());
            std::vector<Value> add;
            for (const Value& x : list_of(proot.at(p).at("parameterIds")).items)
                if (!have.count(x.id())) add.push_back(x);
            report_["inputs"][p] = add.size();
            for (Value& x : add) list_of(root.at(p).at("parameterIds")).items.push_back(std::move(x));
        }
        {
            Value& floats = list_of(root.at("floatParameters").at("parameterIds"));
            bool have_speed = false;
            for (const Value& x : floats.items)
                if (x.id() == kSpeedInput) have_speed = true;
            if (!have_speed) {
                floats.items.push_back(Value::hk(kSpeedInput));
                report_["inputs"]["floatParameters"] = report_["inputs"]["floatParameters"].get<uint64_t>() + 1;
            }
        }
        const size_t used_before = list_of(root.at("usedInputIds").at("parameterIds")).items.size();
        std::vector<const Value*> now;
        for (const Value& w : list_of(root.at("nodeDefinitions")).items) now.push_back(&wrapped_value(w));
        Value used = Value::list();
        for (uint64_t x : used_rule(now)) used.items.push_back(Value::hk(x));
        const size_t used_after = used.items.size();
        root.at("usedInputIds").set("parameterIds", std::move(used));
        uint64_t added = 0, dropped = 0;
        for (const Value& s : list_of(proot.at("syncNodes")).items) {
            const Id a = s.at("node1").id(), b = s.at("node2").id();
            if (copies->count(a) && copies->count(b)) {
                list_of(root.at("syncNodes")).items.push_back(s);
                ++added;
            } else if (copies->count(a) || copies->count(b)) {
                ++dropped;
            }
        }
        const Type* sync_t = types_.get(KPA_NODE "SyncNodesItem_Runtime");
        if (!sync_t) throw PyError("TypeError", "'NoneType' object is not subscriptable");
        const Bytes sync_zeros(sync_t->size, 0);
        const Value sync_blank = Decoder(types_).decode(sync_t, sync_zeros);
        for (const auto& [a_role, b_role] : std::initializer_list<std::pair<const char*, const char*>>{{"walkrun.a", "run.a"}, {"walkrun.b", "run.b"}}) {
            Value entry = sync_blank;
            entry.set("node1", Value::hk(ids[a_role]));
            entry.set("node2", Value::hk(ids[b_role]));
            list_of(root.at("syncNodes")).items.push_back(std::move(entry));
            ++added;
        }
        uint64_t gender = 0;
        for (const Value* v : order) {
            if (type_is(*v, "SampleAnimationClip")) {
                if (!text_is(v->at("animationGenderAlternative"), kZeroGuid)) ++gender;
            } else if (type_is(*v, "BlendSpace_1D")) {
                for (const Value& it : list_of(v->at("items")).items)
                    if (!text_is(it.at("animationGenderAlternative"), kZeroGuid)) ++gender;
            }
        }
        report_["machine"] = kMain;
        ojson st = ojson::array();
        for (const Picked& p : f.picked) st.push_back(py_str(p.machine->at("debugName")) + "/" + py_str(p.state->at("debugName")));
        report_["states"] = std::move(st);
        ojson sty = ojson::array();
        for (const VillagerStyle& s : kVillagerStyles) sty.push_back(s.key);
        report_["styles"] = std::move(sty);
        report_["entryIds"] = entry_ids.size();
        report_["nodesAdded"] = nblock + 4;
        report_["copies"] = order.size();
        report_["usedInputIds"] = used_after - used_before;
        report_["syncNodes"] = {{"added", added}, {"dropped", dropped}};
        report_["genderAlternatives"] = gender;
    }

    const TypeDb& types_;
    std::string missing_;
    ojson report_;
};

}  // namespace

VillagerMergeResult merge_villager(const Bytes* villager, const Bytes* player, const TypeDb& types, const std::string& missing_field) {
    VillagerMerger m(types, missing_field);
    return m.run(villager, player);
}

}  // namespace kpa
