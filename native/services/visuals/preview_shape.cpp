// SPDX-License-Identifier: MIT
// gate: binder visuals (the figure in the game's own character preview: before and after preview.update and the pose tap
// combat.graphEval.poseReady, client drawing only)
// gate: raw-function hooks anim/PoseMatrices via kiln.hooks raw_detour (no gameFunctions id)
// kiln.visuals preview shape (KilnBoneLayerApi.preview; docs/re/bone-layer.md, "The character preview"):
//  - The game updates its preview on one thread: it evaluates the figure's graph, hands the joints to the figure's pose and
//    has the models drawn from it. While such a call runs, the tap lays the shape's lengths and height over that graph's
//    finished pose, the same way as in the world.
//  - Thickness: a link after anim/PoseMatrices scales the matrices made from the pose of that figure.
// Everything is in only while there is a shape, and is put in by the call that sets it: the character creator has no world
// and so no tick to wait for.
#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "bone_run.h"
#include "game_functions/combat.g.h"
#include "game_functions/preview.g.h"
#include "kiln_hook.hpp"
#ifdef _WIN32
#include "kiln_call_site.hpp"
#endif
#include "../owner_retire.h"
#include "preview_shape.h"
#include "preview_subject.h"

namespace kps {
namespace {

namespace gf = kiln::gate::functions;
using Update = gf::preview::update::BeforeEvent;
using PoseTap = gf::combat::graphEval::tap_poseReady;
using kbl::Layer;
using kbl::Posed;
using kbl::Published;
using kbl::Sizes;
using kbl::Thickness;
using kbl::read;
using kbr::guarded;

constexpr char kRow[] = "visuals.body_preview";

Shared g_with;  // written once, before anything can be linked
const KilnCapsApi* g_caps = nullptr;
struct At {
    uint32_t graph = 0, pose = 0, scene = 0, valid = 0;  // in a preview; in its options
} g_at;
uintptr_t g_game_from = 0, g_game_to = 0;  // the game's own code

// ---- what the drawing threads read (heap for the process: never destroyed under a game thread) ----
Published<Thickness>& g_thickness = *new Published<Thickness>();  // by the pose's local joints
std::atomic<bool> g_can{false}, g_on{false};
void* g_matrices_orig = nullptr;  // written by the first link, before the link is in the chain

// The preview whose update runs on this thread, and since when: a call that was under way as the links went out is none.
thread_local const uint8_t* t_preview = nullptr;
thread_local uint32_t t_round = 0;
std::atomic<uint32_t> g_round{0};

std::mutex g_mu;  // the shape and what was made of it; held for a copy or a publish, never over the game
KilnOwner g_shape_owner = 0;
std::shared_ptr<const Layer>& g_now = *new std::shared_ptr<const Layer>();
struct Mesh {
    const uint8_t* preview = nullptr;
    uintptr_t locals = 0;
    std::shared_ptr<const Layer> of;
};
Mesh& g_mesh = *new Mesh();

std::mutex g_arm_mu;  // the links; taken before g_mu
gf::Subscription& g_before = *new gf::Subscription();
gf::Subscription& g_after = *new gf::Subscription();
gf::Subscription& g_tap = *new gf::Subscription();
KilnHandle g_link = 0;
bool g_said = false;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }
void say(int level, const std::string& text) {
    if (g_with.api && g_with.api->log) g_with.api->log(g_with.owner, level, KilnStr{text.data(), text.size()});
}
void report(uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->report) g_caps->report(g_with.owner, ks(kRow), state, reason, KilnStr{text.data(), text.size()});
}
// The game's figure from here on. The links stay in, quiet, until the next call or the unload: this can be a game thread.
void fail(const std::string& why) {
    g_on.store(false, std::memory_order_release);
    if (!g_can.exchange(false)) return;
    say(KILN_LOG_WARN, std::string("visuals: ") + kRow + " is off here: " + why);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}
void faulted() { fail("a read or write in the game faulted; the character preview shows the game's body"); }
void link_disabled(KilnHandle) { faulted(); }

// The pose the matrices of this figure are made from, where thickness goes: once for each shape and pose.
void publish_mesh(const uint8_t* preview, const std::shared_ptr<const Layer>& shape) {
    const uint8_t* store = nullptr;
    kbl::PoseRecord record;
    bool found = false;
    if (!guarded([&] {
            const auto* scene = read<const uint8_t*>(preview + g_at.scene);
            if (scene) store = read<const uint8_t*>(scene + g_with.scene_poses);
            found = kbl::find_pose(store, read<uint32_t>(preview + g_at.pose), *g_with.store, &record) && record.joints == kbl::kJoints;
        }))
        return faulted();
    const uintptr_t locals = found && shape->sizes.any_thickness() ? reinterpret_cast<uintptr_t>(record.locals) : 0;
    std::lock_guard lock(g_mu);
    if (g_now != shape) return;  // another shape came meanwhile: the next frame is its own
    if (g_mesh.preview == preview && g_mesh.locals == locals && g_mesh.of == shape) return;
    g_mesh = {preview, locals, shape};
    std::vector<Published<Thickness>::Row> rows;
    if (locals) {
        auto t = std::make_shared<Thickness>();
        if (kbl::thickness_of(shape->sizes, record.joints, nullptr, *t)) rows.push_back({locals, std::move(t)});
    }
    g_thickness.publish(rows);
}

// ---- the links (the thread the game updates its preview on; the matrices: any) ----
void on_update(Update& ev) {
    t_preview = nullptr;
    t_round = g_round.load();
    if (!g_on.load(std::memory_order_acquire) || !ev.preview) return;
    if (ev.options && !ev.cancelled() && ev.caller() >= g_game_from && ev.caller() < g_game_to) {
        uint8_t valid = 0;
        bool fault = !guarded([&] { valid = read<uint8_t>(static_cast<const uint8_t*>(ev.options) + g_at.valid); });
        KilnCharEditorState state;
        if (valid && kpw::shows(ev.options, &state, &fault)) t_preview = static_cast<const uint8_t*>(ev.preview);
        if (fault) return faulted();
    }
    // Invalid options release the pose. A new subject may also reuse it without changing the pose handle.
    if (!t_preview) {
        std::lock_guard lock(g_mu);
        if (g_mesh.preview == ev.preview && t_round == g_round.load()) {
            g_mesh = {};
            g_thickness.publish({});
        }
    }
}
void on_updated(gf::preview::update::AfterEvent&) { t_preview = nullptr; }

void on_pose_ready(const PoseTap::Event& ev) {
    const uint8_t* preview = t_preview;
    if (!preview || !g_on.load(std::memory_order_acquire) || t_round != g_round.load()) return;
    const void* instance = nullptr;
    if (!guarded([&] { instance = read<const void*>(preview + g_at.graph); })) return faulted();
    if (!instance || instance != ev.instance) return;
    std::shared_ptr<const Layer> shape;
    {
        std::lock_guard lock(g_mu);
        if (t_round != g_round.load()) return;
        shape = g_now;
    }
    if (!shape) return;
    const Posed r = kbl::lay_over(static_cast<uint8_t*>(ev.instance), static_cast<const uint8_t*>(ev.poseStack), ev.pass, *shape,
                                  *g_with.layout, &kbr::run_guarded);
    if (r == Posed::Faulted) return faulted();
    if (r == Posed::Applied) publish_mesh(preview, shape);
}

void hk_pose_matrices(void* out_span, void* in_span, const void* hierarchy) {
    const uint32_t round = g_round.load();
    void (*orig)(void*, void*, const void*) = nullptr;
    std::memcpy(&orig, &g_matrices_orig, sizeof orig);
    orig(out_span, in_span, hierarchy);
    if (!g_on.load(std::memory_order_acquire) || round != g_round.load()) return;
    if (kbl::on_matrices(static_cast<void* const*>(out_span), static_cast<void* const*>(in_span),
                         static_cast<const uint8_t*>(hierarchy), g_thickness, *g_with.layout, &kbr::run_guarded) == Posed::Faulted)
        faulted();
}

// ---- in and out (g_arm_mu held) ----
void disarm() {
    g_on.store(false, std::memory_order_release);
    g_round.fetch_add(1);
    (void)kpw::use(kpw::kShape, false, nullptr);
    g_tap.reset();
    g_before.reset();
    g_after.reset();
    if (g_link) (void)g_with.hooks->revoke(g_link);
    g_link = 0;
}

KilnResult arm(bool thickness) {
    if (!g_after) {
        g_after = gf::preview::update::after<&on_updated>(g_with.owner, 0, 0, "visuals/PreviewUpdated", &link_disabled);
        g_before = gf::preview::update::before<&on_update>(g_with.owner, 0, 0, "visuals/PreviewUpdate", &link_disabled);
        g_tap = PoseTap::observe<&on_pose_ready>(g_with.owner, 0, 0, "visuals/PreviewPose", &link_disabled);
        const KilnResult subject = kpw::use(kpw::kShape, true, &faulted);
        if (!g_after || !g_before || !g_tap || subject != KILN_OK) {
            const int rc = !g_after ? g_after.status() : !g_before ? g_before.status() : !g_tap ? g_tap.status() : subject;
            disarm();
            fail("the preview's update could not be linked (rc=" + std::to_string(rc) + ")");
            return KILN_ERR_UNAVAILABLE;
        }
        if (!g_said) {
            g_said = true;
            say(KILN_LOG_INFO, "visuals: the game's character preview shows a body shape here");
        }
    }
    if (thickness && !g_link) {
        KilnHookOrder order{};
        order.size = sizeof order;
        order.label = ks("visuals/PreviewMatrices");
        void* again = nullptr;
        void** orig = g_matrices_orig ? &again : &g_matrices_orig;
        const KilnResult rc = g_with.hooks->raw_detour(g_with.owner, g_with.matrices_fn, &order,
                                                       reinterpret_cast<void*>(&hk_pose_matrices), orig, &g_link);
        if (rc != KILN_OK) {
            g_link = 0;
            disarm();
            fail("the pose's matrices could not be linked (rc=" + std::to_string(static_cast<int>(rc)) + ")");
            return KILN_ERR_UNAVAILABLE;
        }
    } else if (!thickness && g_link) {
        (void)g_with.hooks->revoke(g_link);
        g_link = 0;
    }
    g_on.store(true, std::memory_order_release);
    return KILN_OK;
}

void publish_shape(KilnOwner owner, std::shared_ptr<const Layer> shape) {
    std::lock_guard lock(g_mu);
    const bool keep = g_shape_owner == owner && shape && shape->sizes.any_thickness();
    g_shape_owner = shape ? owner : 0;
    g_now = std::move(shape);
    if (keep) return;
    g_mesh = {};
    g_thickness.publish({});
}

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_with.api->constant || g_with.api->constant(ks(name), &v) != KILN_OK || v < 0 || v > UINT32_MAX) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

}  // namespace

KilnResult KILN_CALL preview_set(KilnOwner owner, float height, const KilnBoneSizeRow* rows, uint32_t count, uint32_t row_size) {
    if (!owner || !Sizes::usable(height) || (count && (!rows || row_size < sizeof(KilnBoneSizeRow)))) return KILN_ERR_INVALID_ARGUMENT;
    auto shape = std::make_shared<Layer>();
    for (uint32_t i = 0; i < count; ++i) {
        KilnBoneSizeRow r;
        std::memcpy(&r, reinterpret_cast<const uint8_t*>(rows) + size_t{i} * row_size, sizeof r);
        if (!shape->sizes.set(r.joint, r.length, r.thickness)) return KILN_ERR_INVALID_ARGUMENT;
    }
    shape->height = height;
    shape->sized = shape->sizes.any();
    const bool any = shape->sized || height != 1.f, thickness = shape->sizes.any_thickness();
    std::lock_guard arming(g_arm_mu);
    if (any && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!any) {
        {
            std::lock_guard lock(g_mu);
            if (owner != g_shape_owner) return KILN_OK;
        }
        disarm();
        publish_shape(owner, nullptr);
        return KILN_OK;
    }
    if (!g_can.load()) {
        disarm();
        return KILN_ERR_UNAVAILABLE;
    }
    publish_shape(owner, std::move(shape));
    const KilnResult rc = arm(thickness);
    if (rc != KILN_OK) publish_shape(owner, nullptr);
    return rc;
}

bool preview_draws() { return g_can.load(); }

void preview_ready(const KilnCapsApi* caps, const Shared& shared) {
    g_caps = caps;
    g_with = shared;
    if (caps && kiln_caps_held(caps, ks(kRow))) return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
    if (!shared.api->feature || !shared.api->feature(ks(kRow)) || !gf::preview::update::is_resolved() ||
        !cst("preview/figure.graph", &g_at.graph) || !cst("preview/figure.pose", &g_at.pose) ||
        !cst("preview/figure.scene", &g_at.scene) || !cst("preview/options.valid", &g_at.valid) || !kpw::ready(shared.api, shared.owner))
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "sigdb feature visuals.body_preview is off on this build");
#ifdef _WIN32
    kiln::game_image(&g_game_from, &g_game_to);
#else
    // kiln-game-value: not a game value: the host tests' stand-in for the game's code
    g_game_from = 0x1000, g_game_to = 0x2000;
#endif
    g_can.store(true);
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
}

void preview_retire(KilnOwner owner) {
    std::lock_guard arming(g_arm_mu);
    {
        std::lock_guard lock(g_mu);
        if (!g_now || g_shape_owner != owner) return;
    }
    disarm();
    publish_shape(0, nullptr);
}

void preview_unload() {
    std::lock_guard arming(g_arm_mu);
    g_can.store(false);
    disarm();
    publish_shape(0, nullptr);
}

}  // namespace kps
