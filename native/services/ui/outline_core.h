// SPDX-License-Identifier: MIT
// kiln.render's outlines (kiln_render.h v2, 0.2.0-dev.30.3, issue #111): the logic without the game, host-tested by
// tests/outline_test.cpp. outline.cpp is the glue (sigdb, the palette hooks, the stage on dynamic_render_model, the
// client world's entities). RE: docs/re/client-render.md "Highlight groups (outlines)".
//
//  Book    the requests (any thread, one mutex): add, remove, clear, info, the ends (despawn, world, owner, expiry) and,
//          once per client step on the main thread, the plan: per entity its winning request (priority, then newest),
//          and Kiln's groups given to the (colour, pulse) pairs the winners use: 4 and 5, and since 1.0 also 6 and 7
//          when those are not enough and no other tool holds them (OtherTools). set_color changes a running
//          request's colour in place: its group stays, unless a request it shares the group with keeps the old colour.
//  apply   the stage's step (the world's thread, inside dynamic_render_model, which holds the RenderScene): sets each
//          planned model's group through the renderer, takes only an instance whose group is 0 or Kiln's (or one of the
//          game's own 1..3 when the player put mods first; another tool's group never), and gives the instances Kiln no
//          longer wants back to 0 when nobody changed them.
//  ModelCache  which entities' model handles the client Pre reads again this step (kiln.world's verified reads are
//          not free): new ones, stale ones, and each one once per kModelRefreshSteps steps, within a budget per step.
//  palette the colour the renderer gets for one of Kiln's groups this frame (the render thread). They get it after
//          the conversion, leaving both the calls and the resource intact.
//  OtherTools  the models other tools gave a group (seen at the renderer's setter while Kiln wants more than two pairs, or
//          while another tool converts the colours of groups 4 and 5 itself).
//  Copies  (1.0) the living shape through walls: a second render instance of a creature's model on the same animation,
//          moved along the view ray to the eye's side of the walls. Host-tested with a fake CopyIo.
//  shapes  (kiln.render v5, 0.2.0-dev.32.13) a through-walls request's model shape: read_shape copies the model instance's
//          pose and its model head through a MemIo (outline.cpp's guarded reads, a fake in the host test) with the layout
//          sigdb and kiln.types give for the build; the Book keeps the latest per entity and answers outline_shape. A
//          request with KILN_RENDER_OUTLINE_NO_SHAPES (v9, 0.2.0-dev.32.28: Kiln.Ui's Box silhouette) wants none: its
//          entity's shape is read only while another live request on it does (Request::wants_shape, reads_shape).
// No windows.h, no game memory.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <deque>
#include <iterator>
#include <memory>
#include <mutex>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "nlohmann/json.hpp"
#include "services/kiln_render.h"

namespace kout {

// The flag bits outline_add takes (an older kiln-core refuses a later one: KILN_ERR_INVALID_ARGUMENT)
inline constexpr uint32_t kKnownFlags =
    KILN_RENDER_OUTLINE_PULSE | KILN_RENDER_OUTLINE_THROUGH_WALLS | KILN_RENDER_OUTLINE_NO_SHAPES | KILN_RENDER_OUTLINE_COPY;
// keen::HighlightColorIndex Group1..Group4, which the game itself never sets. A slot is an index into this list. Slots 0
// and 1 are Kiln's, except while a tool that colours them too (The Worst Map Mod) has a model in them; 2 and 3 are the
// groups GreeneyeDS' tools use, taken only while none of them does.
inline constexpr size_t kSlots = 4;  // kiln-game-value: not a game value: how many of the groups below Kiln uses
inline constexpr uint8_t kGroups[kSlots] = {4, 5, 6, 7};
inline constexpr uint8_t kOwnSlots = 0b0011, kAllSlots = 0b1111;
inline constexpr uint32_t kMaxPerOwner = 1024;
inline constexpr size_t kEndedKeep = 4096;
inline constexpr uint32_t kPulseMs = 1200;
inline constexpr uint32_t kModelRefreshSteps = 16;  // ModelCache: every handle is read again once per this many steps
inline constexpr uint32_t kModelReadsPerStep = 64;  // ModelCache: kiln.world reads at most per client step

// The game's own highlight groups: the building cursor's InvalidState 1, ValidState 2, MutedState 3. The player's
// "mods-first" lets Kiln cover these and nothing else: another tool's group (Greeneye's Quick Deposit uses 6, Find and
// The Worst Map Mod use 7) is never taken, whatever the setting.
inline bool game_group(int g) { return g >= 1 && g <= 3; }

enum Setting : uint8_t { kGameFirst = 0, kModsFirst = 1, kOff = 2 };

// kiln.json "ui": {"outlines": "game-first" | "mods-first" | "off"}; anything else, or nothing: game-first.
inline Setting parse_setting(std::string_view kiln_json) {
    try {
        const auto doc = nlohmann::json::parse(kiln_json.begin(), kiln_json.end(), nullptr, false, true);
        if (!doc.is_object()) return kGameFirst;
        const auto ui = doc.find("ui");
        if (ui == doc.end() || !ui->is_object()) return kGameFirst;
        const auto v = ui->find("outlines");
        if (v == ui->end() || !v->is_string()) return kGameFirst;
        const std::string s = v->get<std::string>();
        return s == "mods-first" ? kModsFirst : s == "off" ? kOff : kGameFirst;
    } catch (...) {
        return kGameFirst;
    }
}

// The game's keen::Color is 0xAABBGGRR (red in the low byte: the palette's invalid colour 0xFF0000FF is red).
inline uint32_t to_game_color(uint32_t rgba) {
    const uint32_t r = rgba >> 24, g = (rgba >> 16) & 0xFF, b = (rgba >> 8) & 0xFF, a = rgba & 0xFF;
    return a << 24 | b << 16 | g << 8 | r;
}

// One of Kiln's groups as the palette hook reads it: bit 63 on, bit 32 pulse, low 32 bits the game colour.
inline constexpr uint64_t kSlotOn = uint64_t{1} << 63, kSlotPulse = uint64_t{1} << 32;
inline uint64_t slot_word(uint32_t rgba, bool pulse) {
    return kSlotOn | (pulse ? kSlotPulse : 0) | to_game_color(rgba);
}
// The colour the renderer gets for a group this frame: 'original' (the game's palette entry) when Kiln does not use the
// group; else Kiln's colour, its red, green and blue breathing between 40 % and 100 % with a pulse.
inline uint32_t palette_value(uint64_t word, uint32_t original, uint64_t now_ms) {
    if (!(word & kSlotOn)) return original;
    const uint32_t c = static_cast<uint32_t>(word);
    if (!(word & kSlotPulse)) return c;
    const float phase = static_cast<float>(now_ms % kPulseMs) / static_cast<float>(kPulseMs);
    const float gain = 0.4f + 0.6f * (0.5f - 0.5f * std::cos(phase * 6.2831853f));
    auto ch = [&](int shift) {
        return static_cast<uint32_t>(std::lround(static_cast<float>((c >> shift) & 0xFF) * gain)) << shift;
    };
    return (c & 0xFF000000u) | ch(16) | ch(8) | ch(0);
}

// ColorConvert's result, before the game's intensity multiply. Only the current XMM3 value changes.
inline std::array<float, 4> palette_linear(uint32_t c) {
    auto linear = [](uint32_t b) {
        const float x = static_cast<float>(b & 255) / 255.f;
        return x <= 0.04045f ? x / 12.92f : std::pow((x + 0.055f) / 1.055f, 2.4f);
    };
    return {linear(c), linear(c >> 8), linear(c >> 16), static_cast<float>(c >> 24) / 255.f};
}

// Which models carry a group another tool set (the renderer's setter, observed while outline.cpp needs to know).
// seen() runs in the setter's thread, tick() in the stage. No allocation: a fixed open table.
class OtherTools {
public:
    static constexpr size_t kTable = 1024, kMost = 700;
    static constexpr uint32_t kCooldown = 60;  // stage steps a group stays the tool's after its last model let go of it
    void seen(const uint32_t* models, const uint8_t* groups, size_t n) {
        for (size_t i = 0; i < n; ++i) {
            if (groups[i] < kGroups[0] || groups[i] > kGroups[kSlots - 1] || !models[i]) continue;
            std::lock_guard lk(mu_);
            ++revision_;
            if (!put(table_, count_, models[i], groups[i])) overflow_ |= 1u << (groups[i] - kGroups[0]);
            rest_[groups[i] - kGroups[0]] = kCooldown;
            unavailable_.fetch_or(1u << (groups[i] - kGroups[0]));
        }
    }
    // Once per stage step: forgets the models that no longer carry the tool's group.
    void tick(auto&& group_of) {
        uint64_t revision;
        {
            std::lock_guard lk(mu_);
            if (!unavailable_.load()) return;
            snapshot_ = table_;
            revision = revision_;
        }
        // Calls through the Gate may run another observer, including a nested setter.
        next_.fill({});
        size_t left = 0;
        uint8_t held = 0;
        for (const Row& r : snapshot_)
            if (r.model && group_of(r.model) == r.group) {
                put(next_, left, r.model, r.group);
                held |= 1u << (r.group - kGroups[0]);
            }
        std::lock_guard lk(mu_);
        if (revision != revision_) return;  // an intervening setter wins
        table_ = next_;
        count_ = left;
        uint8_t busy = overflow_;  // untracked tool models reserve their group until reset
        for (size_t s = 0; s < kSlots; ++s) {
            if (held & (1u << s)) rest_[s] = kCooldown;
            else if (rest_[s]) --rest_[s];
            if (rest_[s]) busy |= 1u << s;
        }
        unavailable_.store(busy);
    }
    bool holds(uint32_t model) const {
        std::lock_guard lk(mu_);
        if (!count_) return false;
        for (size_t i = home(model), k = 0; k < kTable && table_[i].model; ++k, i = (i + 1) % kTable)
            if (table_[i].model == model) return true;
        return false;
    }
    uint8_t free_slots() const { return kAllSlots & ~unavailable_.load(); }
    void clear() {
        std::lock_guard lk(mu_);
        table_.fill({});
        count_ = 0;
        rest_.fill(0);
        ++revision_;
        overflow_ = 0;
        unavailable_.store(0);
    }

private:
    struct Row {
        uint32_t model = 0;
        uint8_t group = 0;
    };
    using Table = std::array<Row, kTable>;
    static size_t home(uint32_t model) { return (model * 2654435761u) >> 22; }
    static bool put(Table& t, size_t& count, uint32_t model, uint8_t group) {
        for (size_t i = home(model), k = 0; k < kTable; ++k, i = (i + 1) % kTable) {
            if (t[i].model == model) {
                t[i].group = group;
                return true;
            }
            if (t[i].model) continue;
            if (count >= kMost) return false;
            t[i] = {model, group};
            ++count;
            return true;
        }
        return false;
    }
    mutable std::mutex mu_;
    Table table_{}, next_{}, snapshot_{};
    uint64_t revision_ = 0;
    uint8_t overflow_ = 0;
    std::atomic<uint8_t> unavailable_{0};
    size_t count_ = 0;
    std::array<uint32_t, kSlots> rest_{};
};

struct Request {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    KilnEntity entity = 0;
    uint32_t rgba = 0;
    int32_t priority = 0;
    uint32_t flags = 0;
    uint64_t seq = 0;
    uint64_t expire_ms = 0;  // 0: never
    uint32_t state = KILN_RENDER_OUTLINE_WAITING;
    uint32_t reason = KILN_RENDER_OUTLINE_PENDING;
    uint32_t group = 0;
    uint32_t merged = 0;
    int slot = -1;  // the group it had in the last plan (an index into kGroups): kept when its colour changes
    bool pulse() const { return (flags & KILN_RENDER_OUTLINE_PULSE) != 0; }
    // The stage reads the entity's model shape for this request: through walls, and not asked to skip it (the Box skip).
    bool wants_shape() const {
        return (flags & KILN_RENDER_OUTLINE_THROUGH_WALLS) && !(flags & KILN_RENDER_OUTLINE_NO_SHAPES);
    }
    bool wants_copy() const { return (flags & KILN_RENDER_OUTLINE_COPY) != 0; }
};

// What the stage applies: one model per outlined entity and the group it should show.
struct Target {
    KilnEntity entity = 0;
    uint32_t model = 0;  // keen::ecs::ModelComponent.modelHandle; 0 = none known
    uint8_t group = 0;
    bool wall = false;   // a live THROUGH_WALLS request without NO_SHAPES names the entity: the stage reads its shape (v5)
    bool copy = false;   // a live COPY request names the entity and it is alive: the stage keeps a copy of its model (1.0)
};
struct Plan {
    uint64_t generation = 0;
    uint64_t session = 0;  // the client world's session (kiln.world game_world_session) the models belong to
    Setting setting = kGameFirst;
    uint32_t pairs = 0;    // the distinct (colour, pulse) pairs the outlines want
    std::vector<Target> targets;
    std::unordered_map<KilnEntity, size_t> index;  // entity -> its position in targets (one target per entity)
};

// The plan's targets among one slice's entities (ids: the slice's first id, the next one 'stride' bytes further), in
// 'which'. A hash lookup per entity: a slice of thousands with hundreds of outlines stays far inside the stage's budget.
inline void slice_targets(const Plan& plan, const void* ids, uint32_t count, uint32_t stride, std::vector<size_t>& which) {
    which.clear();
    if (!ids || plan.index.empty()) return;
    for (uint32_t r = 0; r < count; ++r) {
        uint32_t id = 0;
        std::memcpy(&id, static_cast<const uint8_t*>(ids) + size_t(r) * stride, sizeof id);
        if (const auto it = plan.index.find(id); it != plan.index.end()) which.push_back(it->second);
    }
}

// What the stage found for plan.targets[i].
enum Result : uint8_t { kNone = 0, kShown = 1, kGame = 2, kNoModel = 3 };
// Whether the stage reads this target's shape this step (outline.cpp read_shapes): the plan marks it and its outline shows.
// A target only NO_SHAPES requests name (the Box skip) is never read: no read of the instance, resource, pose or model.
inline bool reads_shape(const Target& t, uint8_t result) { return t.wall && result == kShown; }

// The renderer as apply() sees it (the game's through outline.cpp, a fake in the host test).
struct RendererIo {
    virtual ~RendererIo() = default;
    virtual int group(uint32_t model) = 0;  // the instance's group, -1 when the handle names no instance (stale, 0)
    virtual void set(const uint32_t* models, const uint8_t* groups, size_t n) = 0;
    virtual void foreign(uint32_t, uint8_t) {}
    virtual bool other_tool(uint32_t) { return false; }  // another tool set the group this instance has
};

// The stage's memory (the world's thread only): the instances that carry a group Kiln set.
struct Applied {
    uintptr_t renderer = 0;
    uint64_t session = 0;
    std::unordered_map<uint32_t, uint8_t> groups;  // model handle -> the group Kiln set
};

// Applies targets[i] for each i in 'which' (all when null); results is resized to plan.targets.size() and filled for
// those. With 'restore', instances Kiln set before and the plan no longer wants go back to 0 when they still show Kiln's
// group. Returns the models written through the setter.
inline uint64_t apply(RendererIo& io, uintptr_t renderer, const Plan& plan, Applied& applied, std::vector<uint8_t>& results,
                      const std::vector<size_t>* which, bool restore) {
    if (applied.renderer != renderer || applied.session != plan.session) {
        // another world (its renderer may sit at the old address): what Kiln set in the old one is gone with it
        applied.groups.clear();
        applied.renderer = renderer;
        applied.session = plan.session;
    }
    results.resize(plan.targets.size(), kNone);
    std::vector<uint32_t> models;
    std::vector<uint8_t> groups;
    const bool mods_first = plan.setting == kModsFirst;
    auto one = [&](size_t i) {
        const Target& t = plan.targets[i];
        if (!t.model || !t.group) {
            results[i] = kNoModel;
            return;
        }
        const int g = io.group(t.model);
        if (g < 0) {
            results[i] = kNoModel;
            applied.groups.erase(t.model);
            return;
        }
        if (g && io.other_tool(t.model)) {  // also when it is the very group Kiln had given it: the tool's now
            applied.groups.erase(t.model);
            results[i] = kGame;
            return;
        }
        const auto it = applied.groups.find(t.model);
        const bool ours = it != applied.groups.end() && it->second == g;
        if (!ours && g >= kGroups[0]) io.foreign(t.model, static_cast<uint8_t>(g));
        if (ours && g == t.group) {
            applied.groups[t.model] = t.group;
            results[i] = kShown;
        } else if (g == 0 || ours || (mods_first && game_group(g))) {
            models.push_back(t.model);
            groups.push_back(t.group);
            applied.groups[t.model] = t.group;
            results[i] = kShown;
        } else {  // the game's own highlight (the building cursor), or another tool's group under any setting: it goes first
            applied.groups.erase(t.model);
            results[i] = kGame;
        }
    };
    if (which) {
        for (size_t i : *which)
            if (i < plan.targets.size()) one(i);
    } else {
        for (size_t i = 0; i < plan.targets.size(); ++i) one(i);
    }
    if (restore) {
        std::unordered_set<uint32_t> wanted;
        for (const Target& t : plan.targets)
            if (t.model && t.group) wanted.insert(t.model);
        for (auto it = applied.groups.begin(); it != applied.groups.end();) {
            if (wanted.count(it->first)) {
                ++it;
                continue;
            }
            if (io.group(it->first) == it->second && !io.other_tool(it->first)) {  // still Kiln's: back to no highlight (Kiln only ever took 0)
                models.push_back(it->first);
                groups.push_back(0);
            }
            it = applied.groups.erase(it);
        }
    }
    if (!models.empty()) io.set(models.data(), groups.data(), models.size());
    return models.size();
}

// ---- mesh shapes of through-walls requests (kiln.render v5, 0.2.0-dev.32.13) ----
inline constexpr uint32_t kMaxHead = 64 * 1024;  // Kiln's maximum model/pose allocation and instance/resource displacement
inline constexpr uint32_t kMaxArray = 4096;
inline constexpr size_t kMaxShapes = 256;  // native model heads retained; other targets keep the box

// Where a model instance's shape is, per build. sigdb (feature ui.world_outline.mesh, read as GreeneyeDS' Quick Deposit
// and Find reach it, MIT): the instance's resource, the resource's model (the in-memory keen::RenderModel) and the
// instance's pose (a keen::WorldTransform). kiln.types by name: everything inside the model and the pose. 0 = unknown.
struct ShapeLayout {
    int64_t inst_resource = 0, res_model = 0, inst_pose = 0;  // sigdb outline/inst.resource, res.model, inst.pose
    uint32_t model_size = 0;                                  // keen::RenderModel
    uint64_t meshes = 0, lods = 0;                            // its BlobArray fields meshes and lods
    uint32_t mesh_size = 0, lod_size = 0;                     // keen::RenderModelMesh, keen::RenderModelLod
    uint32_t pose_size = 0;                                   // keen::WorldTransform
    uint64_t pos[3] = {}, rot[4] = {}, scl[3] = {};           // in the pose: position.x/y/z (32.32 fixed metres),
                                                              // orientation.x/y/z/w, scale.x/y/z (f32)
    bool ok() const {
        const auto fits = [](uint64_t at, uint64_t n, uint32_t size) { return at <= size && n <= size - at; };
        if (inst_resource <= 0 || inst_resource > kMaxHead || res_model < 0 || res_model > kMaxHead ||
            inst_pose < 0 || inst_pose > kMaxHead || !model_size || model_size > kMaxHead ||
            !mesh_size || mesh_size > kMaxHead || !lod_size || lod_size > kMaxHead || !pose_size || pose_size > kMaxHead ||
            !fits(meshes, sizeof(int32_t) + sizeof(uint32_t), model_size) ||
            !fits(lods, sizeof(int32_t) + sizeof(uint32_t), model_size)) return false;
        for (uint64_t at : pos) if (!fits(at, sizeof(int64_t), pose_size)) return false;
        for (uint64_t at : rot) if (!fits(at, sizeof(float), pose_size)) return false;
        for (uint64_t at : scl) if (!fits(at, sizeof(float), pose_size)) return false;
        return true;
    }
};

// Game memory as read_shape sees it: false when the bytes cannot be read (outline.cpp: a structured-exception guard).
struct MemIo {
    virtual ~MemIo() = default;
    virtual bool read(uintptr_t at, void* out, size_t n) = 0;
};

// The length of a model's head (its root struct and its meshes and lods arrays) from the root's bytes; 0 when an array
// is not inside the bounds Kiln reads. A BlobArray is {i32 offset from the field itself, u32 count}.
inline uint32_t head_span(const uint8_t* root, const ShapeLayout& l) {
    if (!root || !l.ok()) return 0;
    uint64_t end = l.model_size;
    auto array = [&](uint64_t field, uint32_t elem) {
        int32_t rel = 0;
        uint32_t count = 0;
        std::memcpy(&rel, root + field, sizeof rel);
        std::memcpy(&count, root + field + sizeof rel, sizeof count);
        if (!count) return true;
        if (rel <= 0 || count > kMaxArray) return false;
        end = std::max<uint64_t>(end, field + static_cast<uint64_t>(rel) + uint64_t{count} * elem);
        return true;
    };
    if (!array(l.meshes, l.mesh_size) || !array(l.lods, l.lod_size)) return 0;
    return end <= kMaxHead ? static_cast<uint32_t>(end) : 0;
}

inline uint64_t fnv1a64(const uint8_t* p, size_t n) {
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 1099511628211ull;
    return h;
}

// One entity's shape at a client step.
struct Shape {
    uint32_t state = KILN_RENDER_SHAPE_NONE;
    uint32_t step = 0;
    double pos[3] = {};
    float rot[4] = {0, 0, 0, 1};
    float scale[3] = {1, 1, 1};
    uint64_t key = 0;
    std::shared_ptr<const std::vector<uint8_t>> head;
};

// The stage's memory per entity (the world's thread only): the model it copied last and that model's root bytes, so a
// head is copied again only when the instance names another model or the model's root changed.
struct HeadCache {
    uintptr_t model = 0;
    std::vector<uint8_t> root;
    std::shared_ptr<const std::vector<uint8_t>> head;
    uint64_t key = 0;
};

// Reads the shape of the model instance at 'inst' into 'out' (state OK or UNREADABLE). 'copied' is set when the head was
// copied (not taken from 'cache').
inline void read_shape(MemIo& io, const ShapeLayout& l, uintptr_t inst, HeadCache& cache, Shape& out,
                       bool* copied = nullptr, bool* faulted = nullptr) {
    if (copied) *copied = false;
    if (faulted) *faulted = false;
    out = {};
    out.state = KILN_RENDER_SHAPE_UNREADABLE;
    if (!l.ok()) { if (faulted) *faulted = true; return; }
    const auto read = [&](uintptr_t base, uint64_t off, void* dst, size_t n) {
        const bool valid = base && off <= UINTPTR_MAX - base && n <= UINTPTR_MAX - (base + off);
        if (valid && io.read(base + static_cast<uintptr_t>(off), dst, n)) return true;
        if (faulted) *faulted = true;
        return false;
    };
    uintptr_t res = 0, model = 0;
    if (!inst || !read(inst, l.inst_resource, &res, sizeof res) || !res ||
        !read(res, l.res_model, &model, sizeof model) || !model) return;
    std::vector<uint8_t> pose(l.pose_size);
    if (!read(inst, l.inst_pose, pose.data(), pose.size())) return;
    for (int k = 0; k < 3; ++k) {
        int64_t fixed = 0;
        std::memcpy(&fixed, pose.data() + l.pos[k], sizeof fixed);
        out.pos[k] = static_cast<double>(fixed) * (1.0 / 4294967296.0);
    }
    for (int k = 0; k < 4; ++k) std::memcpy(&out.rot[k], pose.data() + l.rot[k], sizeof(float));
    for (int k = 0; k < 3; ++k) std::memcpy(&out.scale[k], pose.data() + l.scl[k], sizeof(float));
    // the bounds kiln.markers and the positions check (metres), a unit rotation and a plausible scale (as GreeneyeDS checks)
    auto in = [](double v, double lo, double hi) { return v == v && v >= lo && v <= hi; };
    if (!in(out.pos[0], -1000, 12000) || !in(out.pos[1], -1000, 5000) || !in(out.pos[2], -1000, 12000)) return;
    double norm = 0;
    for (float q : out.rot) {
        if (!std::isfinite(q)) return;
        norm += double(q) * q;
    }
    if (std::fabs(norm - 1) > 0.02) return;
    for (float v : out.scale)
        if (!std::isfinite(v) || std::fabs(v) > 20) return;
    std::vector<uint8_t> root(l.model_size);
    if (!read(model, 0, root.data(), root.size())) return;
    if (!(cache.model == model && cache.head && cache.root == root)) {
        const uint32_t span = head_span(root.data(), l);
        if (!span) return;
        auto head = std::make_shared<std::vector<uint8_t>>(span);
        if (!read(model, 0, head->data(), head->size())) return;
        if (std::memcmp(head->data(), root.data(), root.size()) != 0) return;  // it changed under the read: the next step
        cache.model = model;
        cache.root = std::move(root);
        cache.key = fnv1a64(head->data(), head->size());
        cache.head = std::move(head);
        if (copied) *copied = true;
    }
    out.head = cache.head;
    out.key = cache.key;
    out.state = KILN_RENDER_SHAPE_OK;
}

// ---- living copies (1.0): the shape of a creature through walls ----
// The game draws no highlight through a wall, so Kiln has the renderer draw the creature a second time: an instance of
// the same model, bound to the same animation, in the outline's group. Every point of it is moved toward the eye by one
// factor, which keeps it on the same pixels but puts it on the eye's side of the walls (GreeneyeDS' Find and The Worst
// Map Mod, MIT, showed that this works). step() runs in the stage: it makes, binds and removes. place() runs right
// before the renderer packs the frame's instances, with that frame's camera: moved in the stage, the copies trail a
// turning camera by a frame.
// A handle goes to the renderer only while its instance is the one Kiln made: same renderer, same world session, same
// address, right generation. After a world change the old handles are forgotten, never used.
inline constexpr size_t kMaxCopies = 32;
// kiln-game-value: kiln.types keen::WorldTransform, what the game's create and transform functions take (its size is checked at run time)
inline constexpr uint32_t kPoseBytes = 56;
inline constexpr uint32_t kCopyRetrySteps = 120;  // the game made no copy: the next try is this many steps later
// kiln-game-value: not a game value: where Kiln puts a copy, metres from the eye
inline constexpr double kCopyNearest = 1.5, kCopyFarthest = 12, kCopyPastPlayer = 0.6;
using CopyPose = std::array<uint8_t, kPoseBytes>;

// How far from the eye a copy's nearest point goes: just past the player, who is drawn over it.
inline double copy_nearest(double camera_distance) {
    return std::isfinite(camera_distance) ? std::clamp(camera_distance + kCopyPastPlayer, kCopyNearest, kCopyFarthest) : kCopyNearest;
}

// Same accepted world bounds as the markers and the through-walls box.
inline bool world_coordinate(int axis, double v) {
    return v >= -1000 && v <= (axis == 1 ? 5000 : 12000);
}

// Validate before creating even a parked instance. Never pass a degenerate world transform to the renderer.
inline bool copy_source_ok(const ShapeLayout& l, const CopyPose& pose, float radius) {
    double norm = 0;
    float most = 0;
    for (int k = 0; k < 4; ++k) {
        float q;
        std::memcpy(&q, pose.data() + l.rot[k], sizeof q);
        norm += static_cast<double>(q) * q;
        if (k == 3) continue;
        int64_t fixed;
        std::memcpy(&fixed, pose.data() + l.pos[k], sizeof fixed);
        if (!world_coordinate(k, static_cast<double>(fixed) / 4294967296.0)) return false;
        float s;
        std::memcpy(&s, pose.data() + l.scl[k], sizeof s);
        if (!(s >= 0.001f && s <= 1000.f)) return false;
        most = std::max(most, s);
    }
    const double r = static_cast<double>(radius) * most;
    return norm > 0.99 && norm < 1.01 && r >= 0.05 && r <= 20;
}

// 'pose' moved toward the eye so that the model's nearest point is 'nearest' metres in front of it. False: nothing to
// show (behind the camera, at the camera, nearer than 'nearest' anyway, or a pose or radius that makes no sense).
inline bool copy_pose(const ShapeLayout& l, const double eye[3], const double forward[3], double nearest, float radius, CopyPose& pose) {
    if (!copy_source_ok(l, pose, radius) || !std::isfinite(nearest)) return false;
    double at[3], depth = 0;
    float scale[3], most = 0;
    for (int k = 0; k < 3; ++k) {
        int64_t fixed = 0;
        std::memcpy(&fixed, pose.data() + l.pos[k], sizeof fixed);
        std::memcpy(&scale[k], pose.data() + l.scl[k], sizeof scale[k]);
        at[k] = static_cast<double>(fixed) * (1.0 / 4294967296.0);
        const double d = at[k] - eye[k];
        if (!std::isfinite(d) || std::fabs(d) > 5000 || !std::isfinite(scale[k])) return false;
        depth += d * forward[k];
        most = std::max(most, std::fabs(scale[k]));
    }
    const double r = static_cast<double>(radius) * most;
    if (!std::isfinite(r) || r < 0.05 || r > 20 || !(depth > r + 0.2)) return false;
    const double factor = nearest / (depth - r);
    if (!(factor >= 0.0001 && factor < 1)) return false;
    for (int k = 0; k < 3; ++k) {
        const double position = eye[k] + (at[k] - eye[k]) * factor;
        if (!world_coordinate(k, position)) return false;
        const double value = position * 4294967296.0;
        if (!(value >= -0x1p63 && value < 0x1p63)) return false;
        const auto fixed = static_cast<int64_t>(value);
        scale[k] = static_cast<float>(scale[k] * factor);
        if (!(scale[k] >= 0.000001f)) return false;
        std::memcpy(pose.data() + l.pos[k], &fixed, sizeof fixed);
        std::memcpy(pose.data() + l.scl[k], &scale[k], sizeof scale[k]);
    }
    return true;
}
// Out of sight without being removed: a speck inside the creature.
inline void park_pose(const ShapeLayout& l, CopyPose& pose) {
    for (int k = 0; k < 3; ++k) {
        float s = 0;
        std::memcpy(&s, pose.data() + l.scl[k], sizeof s);
        s *= 0.001f;
        std::memcpy(pose.data() + l.scl[k], &s, sizeof s);
    }
}

// The model instance a copy is made of, as the stage reads it.
struct CopySource {
    uintptr_t resource = 0;  // its model resource: another one means another model
    uint32_t binding = 0;    // the animation it is bound to (0: none)
    float radius = 0;        // keen::RenderModel.wholeModelRadius
    uint8_t guid[16] = {};
    CopyPose pose{};
};
struct CopyIo {
    virtual ~CopyIo() = default;
    virtual bool failed() const { return false; }
    virtual uintptr_t instance(uint32_t handle) = 0;  // 0: the handle names no instance
    virtual bool source(uintptr_t instance, CopySource& out) = 0;
    virtual uint32_t create(const uint8_t guid[16], const CopyPose& pose) = 0;  // 0: the game made none
    virtual void remove(const uint32_t* handles, size_t n) = 0;
    virtual void bind(uint32_t handle, uint32_t binding) = 0;
    virtual void group(uint32_t handle, uint8_t group) = 0;
};
struct CopyMoves {
    std::array<uint32_t, kMaxCopies> handles;
    std::array<CopyPose, kMaxCopies> poses;
    size_t n = 0;
    void add(uint32_t h, const CopyPose& p) { handles[n] = h, poses[n++] = p; }
};

// The world thread takes the batch out of the render hook's reach to step or drop it.
class Copies {
public:
    size_t size() const { return items_.size(); }
    uintptr_t renderer() const { return renderer_; }
    uint64_t session() const { return session_; }

    // The stage: results are apply()'s for the same plan. Fills states for every entity that wants a copy.
    void step(CopyIo& io, const ShapeLayout& l, uintptr_t renderer, const Plan& plan, const std::vector<uint8_t>& results,
              std::unordered_map<KilnEntity, uint32_t>& states) {
        if (renderer != renderer_ || plan.session != session_) {
            forget();
            renderer_ = renderer;
            session_ = plan.session;
        }
        for (Item& it : items_) it.keep = false;
        for (auto it = retry_.begin(); it != retry_.end();) it = --it->second ? std::next(it) : retry_.erase(it);
        for (size_t i = 0; i < plan.targets.size() && i < results.size(); ++i) {
            const Target& t = plan.targets[i];
            if (t.copy && results[i] == kShown) states[t.entity] = one(io, l, t);
        }
        // A refused lookup is different from a stale handle. Keep the batch until a later
        // world-thread cleanup can revalidate it, including after a partially applied remove.
        if (io.failed()) return;
        gone_.clear();
        for (const Item& it : items_)
            if (!it.keep && io.instance(it.handle) == it.instance) gone_.push_back(it.handle);
        if (!io.failed() && !gone_.empty()) io.remove(gone_.data(), gone_.size());
        if (!io.failed()) std::erase_if(items_, [](const Item& it) { return !it.keep; });
    }

    // Right before the frame's instances are packed. moves: placed again; jumps: from or to the parking place (without a
    // motion trail). A null eye parks them all. instance_of(handle) as CopyIo::instance; pose_of(instance, resource, binding, pose) reads
    // where the creature stands in this very frame.
    void place(const ShapeLayout& l, const double* eye, const double* forward, double nearest, auto&& instance_of, auto&& pose_of,
               CopyMoves& moves, CopyMoves& jumps) {
        moves.n = jumps.n = 0;
        for (Item& it : items_) {
            const uintptr_t from = instance_of(it.model);
            CopyPose fresh;
            const bool there = from && pose_of(from, it.resource, it.binding, fresh) && copy_source_ok(l, fresh, it.radius);
            if (there) it.source = fresh;
            CopyPose p = it.source;
            const bool out = there && eye && copy_pose(l, eye, forward, nearest, it.radius, p);
            if (!out && !it.out) continue;  // parked already
            if (!out) {
                p = it.source;  // a refused conversion may already have written one axis
                park_pose(l, p);
            }
            if (out && it.out && p == it.placed) continue;
            if (instance_of(it.handle) != it.instance) continue;  // the stage lets go of it
            (out == it.out ? moves : jumps).add(it.handle, p);
            it.out = out;
            it.placed = p;
        }
    }

    // Every copy still there goes back to the renderer that made it; the caller knows that it is alive.
    void drop(CopyIo& io) {
        gone_.clear();
        for (const Item& it : items_)
            if (io.instance(it.handle) == it.instance) gone_.push_back(it.handle);
        if (!io.failed() && !gone_.empty()) io.remove(gone_.data(), gone_.size());
        if (!io.failed()) forget();
    }
    void forget() {
        items_.clear();
        retry_.clear();
        renderer_ = 0;
        session_ = 0;
    }

private:
    struct Item {
        KilnEntity entity = 0;
        uint32_t model = 0;  // the creature's own instance
        uint32_t handle = 0, binding = 0;
        uintptr_t instance = 0, resource = 0;
        float radius = 0;
        uint8_t group = 0;
        bool keep = false, out = false;
        CopyPose source{}, placed{};
    };
    uint32_t one(CopyIo& io, const ShapeLayout& l, const Target& t) {
        const uintptr_t from = io.instance(t.model);
        CopySource s;
        if (!from || !io.source(from, s)) return KILN_RENDER_COPY_WAITING;
        if (!copy_source_ok(l, s.pose, s.radius)) return KILN_RENDER_COPY_REFUSED;
        auto it = std::find_if(items_.begin(), items_.end(), [&](const Item& x) { return x.entity == t.entity; });
        if (it != items_.end() && (it->model != t.model || it->resource != s.resource || io.instance(it->handle) != it->instance)) {
            if (it->instance && io.instance(it->handle) == it->instance) io.remove(&it->handle, 1);  // another model now
            if (io.failed()) return KILN_RENDER_COPY_WAITING;
            items_.erase(it);
            it = items_.end();
        }
        if (it == items_.end()) {
            if (!(s.radius > 0) || retry_.count(t.entity)) return KILN_RENDER_COPY_REFUSED;
            if (items_.size() >= kMaxCopies) return KILN_RENDER_COPY_NO_ROOM;
            Item x;
            x.entity = t.entity;
            x.model = t.model;
            x.resource = s.resource;
            x.source = s.pose;
            CopyPose parked = s.pose;
            park_pose(l, parked);
            x.handle = io.create(s.guid, parked);
            x.instance = x.handle ? io.instance(x.handle) : 0;
            if (!x.instance) {
                retry_[t.entity] = kCopyRetrySteps;
                return KILN_RENDER_COPY_REFUSED;
            }
            items_.push_back(x);
            it = std::prev(items_.end());
        }
        // Creation and binding can run other observers. Refresh the source before borrowing the
        // animation, and recheck the copy after each call before passing it to another setter.
        if (it->binding != s.binding) {
            const auto current = io.instance(t.model);
            if (!current || !io.source(current, s) || s.resource != it->resource || !copy_source_ok(l, s.pose, s.radius) ||
                io.instance(it->handle) != it->instance) return KILN_RENDER_COPY_WAITING;
            io.bind(it->handle, it->binding = s.binding);
        }
        if (it->group != t.group) {
            if (io.instance(it->handle) != it->instance) return KILN_RENDER_COPY_WAITING;
            io.group(it->handle, it->group = t.group);
        }
        it->keep = true;
        it->source = s.pose;
        it->radius = s.radius;
        return it->out ? KILN_RENDER_COPY_SHOWN : KILN_RENDER_COPY_WAITING;
    }
    uintptr_t renderer_ = 0;
    uint64_t session_ = 0;
    std::vector<Item> items_;
    std::vector<uint32_t> gone_;
    std::unordered_map<KilnEntity, uint32_t> retry_;
};

// The requests. Every member takes the lock; plan() and the ends run on the main thread, the rest anywhere.
class Book {
public:
    struct Slot {
        uint32_t rgba = 0;
        bool pulse = false;
        bool used = false;
    };

    KilnResult add(KilnOwner owner, KilnEntity entity, const KilnRenderOutline& o, uint64_t now_ms, KilnHandle handle) {
        std::lock_guard lk(mu_);
        uint32_t mine = 0;
        for (const Request& r : live_)
            if (r.owner == owner) ++mine;
        if (mine >= kMaxPerOwner) return KILN_ERR_BUFFER_TOO_SMALL;
        Request r;
        r.handle = handle;
        r.owner = owner;
        r.entity = entity;
        r.rgba = o.rgba;
        r.priority = o.priority;
        r.flags = o.flags;
        r.seq = ++seq_;
        r.expire_ms = o.duration_ms ? now_ms + o.duration_ms : 0;
        r.reason = setting_ == kOff ? KILN_RENDER_OUTLINE_SWITCHED_OFF : KILN_RENDER_OUTLINE_PENDING;
        live_.push_back(r);
        return KILN_OK;
    }

    KilnResult info(KilnHandle h, KilnRenderOutlineInfo* out) const {
        std::lock_guard lk(mu_);
        const Request* r = find_any(h);
        if (!r) return KILN_ERR_NOT_FOUND;
        out->state = r->state;
        out->reason = r->reason;
        out->entity = r->entity;
        out->group = r->group;
        out->merged = r->merged;
        // 0.2.0-dev.30.5: a through-walls request that has not ended carries its entity's latest position
        if ((r->flags & KILN_RENDER_OUTLINE_THROUGH_WALLS) && r->state != KILN_RENDER_OUTLINE_ENDED)
            if (const auto it = positions_.find(r->entity); it != positions_.end()) {
                out->position_ok = 1;
                out->position_step = it->second.step;
                for (int k = 0; k < 3; ++k) out->position[k] = it->second.p[k];
            }
        return KILN_OK;
    }

    // ---- positions for through-walls requests (0.2.0-dev.30.5) ----
    // The entities of live requests with KILN_RENDER_OUTLINE_THROUGH_WALLS (sorted, once each); NO_SHAPES ones too: the box
    // is drawn at the entity's position.
    std::vector<KilnEntity> wall_entities() const {
        std::lock_guard lk(mu_);
        std::vector<KilnEntity> v;
        for (const Request& r : live_)
            if (r.flags & KILN_RENDER_OUTLINE_THROUGH_WALLS) v.push_back(r.entity);
        std::sort(v.begin(), v.end());
        v.erase(std::unique(v.begin(), v.end()), v.end());
        return v;
    }
    // The entity's position this client step (ok false: not readable now, forgotten). A finite position in the game's
    // range only (x and z in [-1000, 12000], y in [-1000, 5000] metres, as kiln.markers checks): anything else is not ok.
    void set_position(KilnEntity e, bool ok, const double p[3], uint32_t step) {
        std::lock_guard lk(mu_);
        if (!ok || !world_coordinate(0, p[0]) || !world_coordinate(1, p[1]) || !world_coordinate(2, p[2])) {
            positions_.erase(e);
            return;
        }
        positions_[e] = Pos{{p[0], p[1], p[2]}, step};
    }
    // Forgets the positions of entities no through-walls request names any more.
    void keep_positions(const std::vector<KilnEntity>& wall) {
        std::lock_guard lk(mu_);
        std::erase_if(positions_, [&](const auto& kv) { return !std::binary_search(wall.begin(), wall.end(), kv.first); });
    }

    // ---- shapes of through-walls requests (v5, 0.2.0-dev.32.13) ----
    // The shapes the stage read at its latest step (entity -> shape); entities it did not read have none, or with
    // keep_unread (a step cut short by kiln.ui's frame-read budget: review-outline-read) the shape they had.
    void set_shapes(std::unordered_map<KilnEntity, Shape> shapes, bool keep_unread = false) {
        std::lock_guard lk(mu_);
        if (keep_unread)  // insert keeps the ones read now; kMaxShapes heads at most, as a whole step's
            for (auto it = shapes_.begin(); it != shapes_.end() && shapes.size() < kMaxShapes; ++it) shapes.insert(*it);
        std::erase_if(shapes, [&](const auto& kv) {
            return std::none_of(live_.begin(), live_.end(), [&](const Request& r) {
                return r.entity == kv.first && r.wants_shape();
            });
        });
        shapes_ = std::move(shapes);
    }
    size_t shape_count() const {
        std::lock_guard lk(mu_);
        return shapes_.size();
    }
    // outline_shape: the request's shape; 'off' when mesh shapes are off on this build. head NULL: the record only.
    KilnResult shape(KilnHandle h, KilnRenderOutlineShape* out, void* head, uint32_t cap, bool off) const {
        std::lock_guard lk(mu_);
        const Request* r = find_any(h);
        if (!r) return KILN_ERR_NOT_FOUND;
        // a request that asked for no shapes (NO_SHAPES) has none, even while another request on its entity has them read
        if (!r->wants_shape() || r->state != KILN_RENDER_OUTLINE_SHOWN) return KILN_OK;
        if (off) {
            out->state = KILN_RENDER_SHAPE_OFF;
            return KILN_OK;
        }
        const auto it = shapes_.find(r->entity);
        if (it == shapes_.end()) return KILN_OK;
        const Shape& sh = it->second;
        out->state = sh.state;
        out->step = sh.step;
        if (sh.state != KILN_RENDER_SHAPE_OK || !sh.head) return KILN_OK;
        out->head_bytes = static_cast<uint32_t>(sh.head->size());
        out->model_key = sh.key;
        for (int k = 0; k < 3; ++k) out->position[k] = sh.pos[k];
        for (int k = 0; k < 4; ++k) out->rotation[k] = sh.rot[k];
        for (int k = 0; k < 3; ++k) out->scale[k] = sh.scale[k];
        if (!head) return KILN_OK;
        if (cap < sh.head->size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(head, sh.head->data(), sh.head->size());
        return KILN_OK;
    }

    KilnResult remove(KilnHandle h) {
        std::lock_guard lk(mu_);
        for (size_t i = 0; i < live_.size(); ++i)
            if (live_[i].handle == h) {
                end_at(i, KILN_RENDER_OUTLINE_REMOVED);
                return KILN_OK;
            }
        return find_any(h) ? KILN_OK : KILN_ERR_NOT_FOUND;  // ended already: nothing more to do
    }

    // Ends the owner's live requests (REMOVED); its requests that had ended before are forgotten.
    void clear(KilnOwner owner) {
        std::lock_guard lk(mu_);
        std::erase_if(ended_, [&](const Request& r) { return r.owner == owner; });
        end_if([&](const Request& r) { return r.owner == owner; }, KILN_RENDER_OUTLINE_REMOVED);
    }
    void end_owner(KilnOwner owner, uint32_t reason) {
        std::lock_guard lk(mu_);
        end_if([&](const Request& r) { return r.owner == owner; }, reason);
    }
    void end_entity(KilnEntity e, uint32_t reason) {
        std::lock_guard lk(mu_);
        end_if([&](const Request& r) { return r.entity == e; }, reason);
    }
    void end_all(uint32_t reason) {
        std::lock_guard lk(mu_);
        end_if([](const Request&) { return true; }, reason);
    }
    void expire(uint64_t now_ms) {
        std::lock_guard lk(mu_);
        end_if([&](const Request& r) { return r.expire_ms && now_ms >= r.expire_ms; }, KILN_RENDER_OUTLINE_EXPIRED);
    }

    std::vector<KilnEntity> entities() const {
        std::lock_guard lk(mu_);
        std::vector<KilnEntity> v;
        for (const Request& r : live_) v.push_back(r.entity);
        std::sort(v.begin(), v.end());
        v.erase(std::unique(v.begin(), v.end()), v.end());
        return v;
    }
    std::vector<KilnOwner> owners() const {
        std::lock_guard lk(mu_);
        std::vector<KilnOwner> v;
        for (const Request& r : live_) v.push_back(r.owner);
        std::sort(v.begin(), v.end());
        v.erase(std::unique(v.begin(), v.end()), v.end());
        return v;
    }
    size_t live() const {
        std::lock_guard lk(mu_);
        return live_.size();
    }
    Setting setting() const {
        std::lock_guard lk(mu_);
        return setting_;
    }

    // ---- the colour of a running request (1.0) ----
    // The request keeps its place in the order and, unless another outline shares its group, its group: the next plan
    // gives the renderer the new colour. No allocation.
    KilnResult set_color(KilnHandle h, uint32_t rgba, bool pulse) {
        std::lock_guard lk(mu_);
        for (Request& r : live_)
            if (r.handle == h) {
                r.rgba = rgba;
                r.flags = pulse ? r.flags | KILN_RENDER_OUTLINE_PULSE : r.flags & ~uint32_t{KILN_RENDER_OUTLINE_PULSE};
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;  // ended, or never one
    }
    KilnResult color(KilnHandle h, KilnRenderOutlineColor* out) const {
        std::lock_guard lk(mu_);
        const Request* r = find_any(h);
        if (!r) return KILN_ERR_NOT_FOUND;
        out->rgba = r->rgba;
        out->pulse = r->pulse() ? 1 : 0;
        if (r->state == KILN_RENDER_OUTLINE_SHOWN && r->slot >= 0 && last_[r->slot].used) {
            out->shown_rgba = last_[r->slot].rgba;
            out->shown_pulse = last_[r->slot].pulse ? 1 : 0;
        }
        return KILN_OK;
    }
    // How many colours the last plan had room for, used and was asked for.
    struct Colors {
        uint32_t room = 0, used = 0, wanted = 0;
    };
    Colors colors() const {
        std::lock_guard lk(mu_);
        Colors c;
        for (const Slot& s : last_) c.used += s.used;
        c.room = static_cast<uint32_t>(std::popcount(usable_));
        c.wanted = wanted_;
        return c;
    }

    // ---- living copies (1.0) ----
    std::vector<KilnEntity> copy_entities() const {
        std::lock_guard lk(mu_);
        std::vector<KilnEntity> v;
        for (const Request& r : live_)
            if (r.wants_copy()) v.push_back(r.entity);
        std::sort(v.begin(), v.end());
        v.erase(std::unique(v.begin(), v.end()), v.end());
        return v;
    }
    // The entities (sorted) of COPY requests that have died: no copy, whatever the request says.
    void set_dead(std::vector<KilnEntity> dead) {
        std::lock_guard lk(mu_);
        dead_ = std::move(dead);
    }
    // What became of each copy at the stage's latest step (entity -> KILN_RENDER_COPY_*).
    void set_copies(std::unordered_map<KilnEntity, uint32_t> states) {
        std::lock_guard lk(mu_);
        copies_ = std::move(states);
    }
    KilnResult copy_state(KilnHandle h, uint32_t* state) const {
        std::lock_guard lk(mu_);
        const Request* r = find_any(h);
        if (!r) return KILN_ERR_NOT_FOUND;
        *state = KILN_RENDER_COPY_NONE;
        if (!r->wants_copy() || r->state == KILN_RENDER_OUTLINE_ENDED) return KILN_OK;
        if (std::binary_search(dead_.begin(), dead_.end(), r->entity)) *state = KILN_RENDER_COPY_DEAD;
        else if (r->state == KILN_RENDER_OUTLINE_SHOWN) {
            const auto it = copies_.find(r->entity);
            *state = it == copies_.end() ? static_cast<uint32_t>(KILN_RENDER_COPY_WAITING) : it->second;
        }
        return KILN_OK;
    }

    // The plan for this step: models[entity] = its model handle now (absent or 0: none). Fills slots[0..3] (kGroups) and
    // the requests' states. Requests whose entity's model is unknown wait (NO_MODEL). usable: the slots Kiln may use now
    // (none: its own two, shared with whoever took them).
    Plan plan(const std::unordered_map<KilnEntity, uint32_t>& models, Setting setting, Slot slots[kSlots], uint64_t session = 0,
              uint8_t usable = kOwnSlots) {
        std::lock_guard lk(mu_);
        setting_ = setting;
        Plan p;
        p.generation = ++generation_;
        p.session = session;
        p.setting = setting;
        std::fill_n(slots, kSlots, Slot{});
        usable &= kAllSlots;
        usable_ = usable;
        wanted_ = 0;
        plan_entities_.clear();
        plan_generation_ = p.generation;
        // winners: per entity the highest priority, then the newest
        std::unordered_map<KilnEntity, size_t> win;
        for (size_t i = 0; i < live_.size(); ++i) {
            auto [it, fresh] = win.try_emplace(live_[i].entity, i);
            if (!fresh && better(live_[i], live_[it->second])) it->second = i;
        }
        std::unordered_set<KilnEntity> walls;  // entities a live request that wants a shape names (their shapes are read)
        for (Request& r : live_) {
            r.group = r.merged = 0;
            if (r.wants_shape()) walls.insert(r.entity);
        }
        if (setting == kOff) {
            for (Request& r : live_) set_state(r, KILN_RENDER_OUTLINE_WAITING, KILN_RENDER_OUTLINE_SWITCHED_OFF);
            std::fill_n(last_, kSlots, Slot{});
            for (Request& r : live_) r.slot = -1;
            return p;
        }
        // (colour, pulse) pairs of the winners, best first; the best get a group each (a pair keeps last step's group
        // while it is among them, and a request whose colour changed keeps its own), the others share the group whose
        // colour is nearest
        struct Pair {
            uint32_t rgba;
            bool pulse;
            size_t best;  // index into live_ of its best winner
            int slot = -1;
            bool merged = false;
        };
        std::vector<Pair> pairs;
        for (const auto& [e, i] : win) {
            const Request& r = live_[i];
            auto f = std::find_if(pairs.begin(), pairs.end(), [&](const Pair& x) { return x.rgba == r.rgba && x.pulse == r.pulse(); });
            if (f == pairs.end()) pairs.push_back({r.rgba, r.pulse(), i});
            else if (better(r, live_[f->best])) f->best = i;
        }
        std::sort(pairs.begin(), pairs.end(), [&](const Pair& a, const Pair& b) { return better(live_[a.best], live_[b.best]); });
        p.pairs = wanted_ = static_cast<uint32_t>(pairs.size());
        const size_t taken = std::min<size_t>(pairs.size(), static_cast<size_t>(std::popcount(usable)));
        if (!usable) {
            std::fill_n(last_, kSlots, Slot{});
            for (Request& r : live_) {
                r.slot = -1;
                set_state(r, KILN_RENDER_OUTLINE_GAME, KILN_RENDER_OUTLINE_OK);
            }
            return p;
        }
        uint8_t left = usable;  // the groups still to give
        auto take = [&](Pair& x, int s) {
            if (x.slot >= 0 || s < 0 || !(left >> s & 1)) return;
            x.slot = s;
            left &= static_cast<uint8_t>(~(1u << s));
        };
        // Keep an exclusive group's model in place even when two callers swap colours.
        // For a split, give the unchanged pair first claim on its old slot.
        std::array<size_t, kSlots> owners{};
        for (const auto& [e, i] : win)
            if (live_[i].slot >= 0) ++owners[live_[i].slot];
        for (size_t k = 0; k < taken; ++k) {
            const int s = live_[pairs[k].best].slot;
            if (s >= 0 && owners[s] == 1) take(pairs[k], s);
        }
        for (size_t k = 0; k < taken; ++k)
            for (int s = 0; s < static_cast<int>(kSlots); ++s)
                if (last_[s].used && last_[s].rgba == pairs[k].rgba && last_[s].pulse == pairs[k].pulse) take(pairs[k], s);
        for (size_t k = 0; k < taken; ++k) take(pairs[k], live_[pairs[k].best].slot);
        for (size_t k = 0; k < taken; ++k) take(pairs[k], std::countr_zero(left));
        for (size_t k = 0; k < taken; ++k) slots[pairs[k].slot] = Slot{pairs[k].rgba, pairs[k].pulse, true};
        for (size_t k = taken; k < pairs.size(); ++k) {
            uint64_t best_d = UINT64_MAX;
            pairs[k].merged = true;
            for (size_t j = 0; j < taken; ++j) {
                const uint64_t d = distance(pairs[k].rgba, pairs[j].rgba);
                if (d < best_d) best_d = d, pairs[k].slot = pairs[j].slot;
            }
        }
        std::copy_n(slots, kSlots, last_);
        // targets in entity order (deterministic)
        std::vector<std::pair<KilnEntity, size_t>> order(win.begin(), win.end());
        std::sort(order.begin(), order.end());
        for (const auto& [e, i] : order) {
            Request& r = live_[i];
            const auto pf = std::find_if(pairs.begin(), pairs.end(), [&](const Pair& x) { return x.rgba == r.rgba && x.pulse == r.pulse(); });
            r.group = kGroups[pf->slot];
            r.slot = pf->slot;
            r.merged = pf->merged ? 1 : 0;
            const auto m = models.find(e);
            const uint32_t model = m == models.end() ? 0 : m->second;
            p.index.emplace(e, p.targets.size());
            p.targets.push_back({e, model, kGroups[pf->slot], walls.count(e) > 0,
                                 r.wants_copy() && !std::binary_search(dead_.begin(), dead_.end(), e)});
            plan_entities_.push_back(e);
            if (!model) set_state(r, KILN_RENDER_OUTLINE_WAITING, KILN_RENDER_OUTLINE_NO_MODEL);
            else if (r.state != KILN_RENDER_OUTLINE_SHOWN && r.state != KILN_RENDER_OUTLINE_GAME)
                set_state(r, KILN_RENDER_OUTLINE_WAITING, KILN_RENDER_OUTLINE_PENDING);
        }
        for (size_t i = 0; i < live_.size(); ++i)
            if (win.find(live_[i].entity)->second != i) {
                set_state(live_[i], KILN_RENDER_OUTLINE_WAITING, KILN_RENDER_OUTLINE_OUTSHONE);
                live_[i].group = 0;
                live_[i].slot = -1;
            }
        return p;
    }

    // What the stage found for the plan of 'generation' (res[i] for its targets[i]).
    void results(uint64_t generation, const std::vector<uint8_t>& res) {
        std::lock_guard lk(mu_);
        if (generation != plan_generation_) return;  // an older plan's: the next one decides
        std::unordered_map<KilnEntity, uint8_t> by;  // one pass over the requests, not one per target
        by.reserve(plan_entities_.size());
        for (size_t i = 0; i < res.size() && i < plan_entities_.size(); ++i) by.emplace(plan_entities_[i], res[i]);
        for (Request& r : live_) {
            if (r.reason == KILN_RENDER_OUTLINE_OUTSHONE) continue;
            const auto it = by.find(r.entity);
            if (it == by.end()) continue;
            if (it->second == kShown) set_state(r, KILN_RENDER_OUTLINE_SHOWN, KILN_RENDER_OUTLINE_OK);
            else if (it->second == kGame) set_state(r, KILN_RENDER_OUTLINE_GAME, KILN_RENDER_OUTLINE_OK);
            else if (it->second == kNoModel) set_state(r, KILN_RENDER_OUTLINE_WAITING, KILN_RENDER_OUTLINE_NO_MODEL);
        }
    }

    struct Counts {
        uint32_t requests = 0, entities = 0, shown = 0, game = 0, no_model = 0;
    };
    Counts counts() const {
        std::lock_guard lk(mu_);
        Counts c;
        std::unordered_map<KilnEntity, int> state;  // per entity, its winner's: 1 shown, 2 game, 3 no model, 0 other
        for (const Request& r : live_) {
            ++c.requests;
            int s = 0;
            if (r.reason == KILN_RENDER_OUTLINE_OUTSHONE) s = -1;
            else if (r.state == KILN_RENDER_OUTLINE_SHOWN) s = 1;
            else if (r.state == KILN_RENDER_OUTLINE_GAME) s = 2;
            else if (r.reason == KILN_RENDER_OUTLINE_NO_MODEL) s = 3;
            auto [it, fresh] = state.try_emplace(r.entity, s);
            if (!fresh && s >= 0) it->second = s;
        }
        c.entities = static_cast<uint32_t>(state.size());
        for (const auto& [e, s] : state) {
            if (s == 1) ++c.shown;
            else if (s == 2) ++c.game;
            else if (s == 3) ++c.no_model;
        }
        return c;
    }

private:
    static bool better(const Request& a, const Request& b) {
        return a.priority != b.priority ? a.priority > b.priority : a.seq > b.seq;
    }
    static uint64_t distance(uint32_t a, uint32_t b) {
        uint64_t d = 0;
        for (int s = 8; s <= 24; s += 8) {
            const int64_t x = static_cast<int64_t>((a >> s) & 0xFF) - static_cast<int64_t>((b >> s) & 0xFF);
            d += static_cast<uint64_t>(x * x);
        }
        return d;
    }
    static void set_state(Request& r, uint32_t state, uint32_t reason) {
        r.state = state;
        r.reason = reason;
    }
    const Request* find_any(KilnHandle h) const {
        for (const Request& r : live_)
            if (r.handle == h) return &r;
        for (const Request& r : ended_)
            if (r.handle == h) return &r;
        return nullptr;
    }
    void end_at(size_t i, uint32_t reason) {
        Request r = live_[i];
        r.state = KILN_RENDER_OUTLINE_ENDED;
        r.reason = reason;
        r.group = r.merged = 0;
        r.slot = -1;
        live_.erase(live_.begin() + static_cast<ptrdiff_t>(i));
        if (live_.empty()) {
            wanted_ = 0;
            std::fill_n(last_, kSlots, Slot{});
        }
        if (r.wants_shape() &&
            std::none_of(live_.begin(), live_.end(), [&](const Request& other) {
                return other.entity == r.entity && other.wants_shape();
            })) shapes_.erase(r.entity);
        ended_.push_back(r);
        while (ended_.size() > kEndedKeep) ended_.pop_front();
    }
    template <class F>
    void end_if(F&& f, uint32_t reason) {
        for (size_t i = 0; i < live_.size();)
            if (f(live_[i])) end_at(i, reason);
            else ++i;
    }

    mutable std::mutex mu_;
    struct Pos {
        double p[3];
        uint32_t step;
    };
    std::unordered_map<KilnEntity, Pos> positions_;  // through-walls requests' entities (0.2.0-dev.30.5)
    std::unordered_map<KilnEntity, Shape> shapes_;   // their shapes at the stage's latest step (0.2.0-dev.32.13)
    std::vector<Request> live_;
    std::deque<Request> ended_;
    Slot last_[kSlots];
    uint8_t usable_ = kOwnSlots;  // the groups the last plan could give, and the pairs it was asked for
    uint32_t wanted_ = 0;
    std::vector<KilnEntity> dead_;                        // COPY requests' entities that have died (sorted)
    std::unordered_map<KilnEntity, uint32_t> copies_;     // entity -> KILN_RENDER_COPY_* at the stage's latest step
    std::vector<KilnEntity> plan_entities_;
    uint64_t seq_ = 0, generation_ = 0, plan_generation_ = 0;
    Setting setting_ = kGameFirst;
};

// The entities' model handles between steps (main thread only). kiln.world's verified ECS reads resolve the engine's
// owners several times per read (tens of microseconds for entity_validate + ecs_snapshot), so reading every outlined
// entity every step would cost the main thread milliseconds with a few hundred outlines. A handle is read when it is
// due: a new entity, one whose handle the stage found naming no instance (stale: the model was destroyed or remade),
// and every entity once per kModelRefreshSteps steps (spread over the steps by entity id), at most kModelReadsPerStep
// reads a step, stale ones first. Between reads the stage's own check (Instance with the handle's generation) catches a
// destroyed model at once. A component that still names an instance the stage found destroyed (a hidden entity) is
// remembered as dead and planned as no model until it names another one.
class ModelCache {
public:
    // entities: the book's (sorted, unique). read(e) -> the entity's model handle now (0: none), called for those due.
    // Fills 'out' with every known live handle; returns how many were read.
    template <class Read>
    uint32_t update(const std::vector<KilnEntity>& entities, uint64_t step, Read&& read,
                    std::unordered_map<KilnEntity, uint32_t>& out) {
        for (auto it = map_.begin(); it != map_.end();)  // entities without a live request any more
            it = std::binary_search(entities.begin(), entities.end(), it->first) ? std::next(it) : map_.erase(it);
        for (KilnEntity e : entities) {
            auto [it, fresh] = map_.try_emplace(e);
            if (!fresh && it->second.due == kNotDue && (e + step) % kModelRefreshSteps == 0) it->second.due = kDue;
        }
        uint32_t reads = 0;
        for (const uint8_t pass : {kStale, kDue})
            for (KilnEntity e : entities) {
                if (reads >= kModelReadsPerStep) break;
                Entry& en = map_[e];
                if (en.due != pass) continue;
                const uint32_t m = read(e);
                ++reads;
                if (pass == kStale && m && m == en.model) en.dead = m;  // the component still names the destroyed one
                en.model = m;
                en.due = kNotDue;
            }
        for (KilnEntity e : entities) {
            const auto it = map_.find(e);
            if (it != map_.end() && it->second.model && it->second.model != it->second.dead) out[e] = it->second.model;
        }
        return reads;
    }
    // The stage found no instance for 'model', the handle planned for 'e': read it again first thing next step.
    void stale(KilnEntity e, uint32_t model) {
        const auto it = map_.find(e);
        if (it == map_.end() || !model || it->second.model != model || it->second.dead == model) return;
        it->second.due = kStale;
    }
    void clear() { map_.clear(); }
    size_t size() const { return map_.size(); }

private:
    enum : uint8_t { kNotDue = 0, kDue = 1, kStale = 2 };
    struct Entry {
        uint32_t model = 0;
        uint32_t dead = 0;  // a handle the stage found destroyed that the component still named at the next read
        uint8_t due = kDue;
    };
    std::unordered_map<KilnEntity, Entry> map_;
};

}  // namespace kout
