// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.preview's client-only producer result, owned UI play-data snapshot and its own engine preview)
// gate: raw-function resolves non-function data/rdata/vtable symbols preview/FactorySize, preview/UiContext, preview/AnimationGuidText, preview/Gender0Guid, preview/Gender1Guid, preview/HashGuidText, preview/DegreesToRadians, preview/VulkanBackendVtable and return marker preview/SubjectResolveReturn via api->symbol; all functions and mid-hooks use kiln::gate::functions
// kiln.preview: contract/lifetime, the game's gear/appearance input refresh (2b), since step 2c Kiln's own preview
// instance per live handle, rendered into Kiln-owned engine targets inside the game's own frame recording, and since
// step 3 the bridge: each published target's VkImage is an external texture of Kiln's overlay (kui::vk, vk_external.h)
// that kiln.ui's image draws (UiDraw.Image, RenderDraw.Image) sample; ui.character_preview reports when that works.
// Static proof of every call, hook site and offset: character_preview_sigdb_test.py (sigdb client.d/character-preview),
// for each client build the feature's qualification names (the addresses below are client 26430625's; every value the
// code uses comes from sigdb per build, preview_qualified_build).
//  - RecordFrame entry (0x140861990): the application in RCX, kept for this call only (thread-local).
//  - RecordHook (+0x5ef, before the frame context load and its finalizer): with work, the application check (R14 ==
//    application + 0x34428) and a live frame context [RBP-0x38], the core retires what is done and, with demand, a
//    ready client and fresh inputs, updates and renders each live preview into its slot target with that context.
//    Never 0x1400fde00, never the finalizer, never the stock preview's options or target.
//  - TeardownHook (ClientTeardown+0x4e6): the client's shutdown destroys its stock preview and the shared services
//    Kiln's instances borrow; Kiln destroys its own instances of that client first.
//  - The draw (the overlay's present thread, inside its frame): a preview's kiln.ui image samples the newest published
//    target's texture, only on the thread that recorded it (the game records, submits and presents a frame in one call
//    on one thread: r167c sections 2-3), and marks that overlay frame its last use; a target is rendered into again or
//    released only after that frame completed.
#include <windows.h>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <limits>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>
#include "game_functions/preview.g.h"
#include "game_functions/ui.g.h"
#include "game_functions/visuals.g.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "character_preview_subjects.h"
#include "character_preview.h"
#include "character_preview_backend.h"
#include "character_preview_core.h"
#include "gpu_frames.h"
#include "native_images.h"
#include "overlay_store.h"
#include "scene_picture.h"
#include "work_time.h"
#include "services/kiln_assets.h"
#include "services/kiln_bone_layer.h"
#include "self_invisible_logic.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_hooks.h"
#include "view_room.h"
#include "vk_external.h"

namespace {
std::mutex g_preview_mu; // outer lock: native-image ownership, the core, the backend and every engine call below
kpreview::Subjects g_subjects;
bool g_subjects_installed = false;
kpreview::Core g_previews; // NULL backend until on_ready attaches the engine backend (advertised since step 3)
const KilnClientApi* g_preview_client = nullptr;
const KilnApi* g_preview_api = nullptr;
KilnOwner g_preview_owner = 0;
std::atomic<uint32_t> g_preview_live{0};
// A pose request only needs a fresh prefix. It does not schedule a preview or change the inventory picture.
std::atomic<uint32_t> g_producer_demand{0};
uint32_t g_pose_player = 0;
uint64_t g_pose_floor = 0;
const KilnBoneLayerApi* g_bones = nullptr;
std::atomic<uint32_t> g_preview_local_live{0}; // live local-player previews only (drives LocalProducer force)
std::atomic<bool> g_preview_work{false};       // live handles or queued retirement: the recording hooks do anything
std::atomic<uint64_t> g_preview_refreshes{0};  // forced producer refreshes (2b's result site)
uint64_t g_preview_refresh_floor = 0;          // refreshes when demand last rose from zero (g_preview_mu)
kpreview::InputLayout g_preview_inputs;
bool g_preview_inputs_ready = false; // protected by g_preview_mu
uint64_t g_preview_copy_sequence = 0;
std::atomic<uintptr_t> g_ui_slot{0};
std::atomic<uint32_t> g_scene_pool_slots{0};  // extra renderScenePool slots granted by preview/RendererInit
std::atomic<uint64_t> g_diag_entry_hits{0};
std::atomic<uint64_t> g_diag_hook_hits{0};
std::atomic<bool> g_diag_r14_ok{false};
std::atomic<bool> g_diag_ctx_ok{false};
// Kiln's preview's 3D scene as the last Render left it, for the waiting line: its size (width | height << 32, 0: never
// sized) and its scene resource handle (0: not loaded). g_diag_recorder is what Render did: its status byte, which the
// game writes 0 or 1 to (1: the picture is drawn and every readiness bit is set), or one of Kiln's own marks:
// kRecorderNotReached (still there after the call: Render left before the inner recorder), kRecorderDrawn (a picture was
// drawn while the game still had something to load, which it shows all the same); 0 is then a recorder that drew
// nothing and cleared the target. kRecorderNone before the first Render.
constexpr uint8_t kRecorderNotReached = 2, kRecorderDrawn = 3, kRecorderNone = 0xff;  // kiln-game-value: not a game value: Kiln's own marks; the game writes 0 or 1 there
std::atomic<uint64_t> g_diag_scene_size{0};
std::atomic<uint32_t> g_diag_scene_resource{0};
std::atomic<uint8_t> g_diag_recorder{kRecorderNone};
// The engine format (= VkFormat) of the last picture handed to the overlay, 0 before the first: the game picks it from the
// screen's surface, so a picture that is ready and looks wrong or see-through is read together with it.
std::atomic<uint32_t> g_diag_format{0};

// The draw table (step 3): each live preview image's newest published texture, for kiln.ui's image draws on the
// overlay's present thread. g_draw_mu is a leaf; the overlay's lookup and its mark of that texture's last use are one
// step under it, so a target the table no longer names is never newly sampled after the recording hook rebuilt it.
std::mutex g_draw_mu;
std::unordered_map<KilnHandle, uint64_t> g_draw;
std::thread::id g_draw_thread;   // the recording hook's thread: the only one the targets may be sampled on (g_draw_mu)
uint64_t g_draw_gen = 0;         // the core's publish generation g_draw was built from (g_preview_mu)
std::atomic<bool> g_draw_thread_said{false};
uint64_t g_ext_gen = 0;          // the overlay's external-texture generation the handles last saw (g_preview_mu)

// g_preview_mu held.
void sync_draw_locked() {
    const uint64_t gen = g_previews.publish_generation();
    if (gen == g_draw_gen) return;
    g_draw_gen = gen;
    const auto drawn = g_previews.drawn();
    std::lock_guard lk(g_draw_mu);
    g_draw.clear();
    for (const auto& [image, texture] : drawn) g_draw[image] = texture;
}

void update_preview_demand() {
    g_subjects.prune([](KilnHandle h) { return g_previews.is_live(h); });
    const uint32_t live = g_previews.demand();
    const size_t subjects = g_subjects.count();
    const uint32_t local_live = live > subjects ? static_cast<uint32_t>(live - subjects) : 0;
    if (local_live && !g_preview_local_live.load(std::memory_order_relaxed))
        g_preview_refresh_floor = g_preview_refreshes.load(std::memory_order_acquire);  // older UI play data is not fresh
    g_preview_live.store(live, std::memory_order_release);
    g_preview_local_live.store(local_live, std::memory_order_release);
    g_producer_demand.store(local_live || g_pose_player, std::memory_order_release);
    g_preview_work.store(g_previews.busy(), std::memory_order_release);
    sync_draw_locked();
}

// ui.character_preview (kiln.caps). What on_ready found (g_preview_mu); the row is computed and reported outside
// g_preview_mu (a caps subscriber may call kiln.preview), serialized by g_cap_mu.
const KilnCapsApi* g_caps = nullptr;
std::mutex g_cap_mu;
bool g_cap_client = true, g_cap_sites = false, g_cap_installed = false;
char g_cap_sites_why[160] = "", g_cap_build_why[160] = "";
uint32_t g_cap_subject_reason = KILN_CAP_REASON_SYMBOL_MISSING;
char g_cap_subject_why[160] = "";
std::atomic<bool> g_cap_dirty{false};  // a fault turned the backend off: report at the next point outside g_preview_mu

// The first name that did not resolve (on_ready).
bool site_missing(const char* name) {
    if (!*g_cap_sites_why) std::snprintf(g_cap_sites_why, sizeof g_cap_sites_why, "%s did not resolve", name);
    return false;
}

struct PreviewGfSubs {
    kiln::gate::functions::Subscription subject, retire, insert;
    kiln::gate::functions::Subscription predicate;
    kiln::gate::functions::Subscription teardown;
    kiln::gate::functions::Subscription record_entry;
    kiln::gate::functions::Subscription record_hook;
    kiln::gate::functions::Subscription ui_slot;
    kiln::gate::functions::Subscription renderer_init;
};
PreviewGfSubs& preview_gf_subs() {
    static auto* s = new PreviewGfSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* preview_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_preview_api && g_preview_api->size >= offsetof(KilnApi, service) + sizeof(g_preview_api->service) &&
        g_preview_api->service) {
        return kiln::gate::functions::bind_from(g_preview_api);
    }
    return nullptr;
}

// Installed ONLY at LocalProducer+0x97, after its local-player match and predicate call, before test al,al. Never
// patch the shared predicate, any other caller, HUD-screen selection or stock options/target. With zero demand this
// is one atomic load and no register write. The game's following test instruction sets flags as it always did.
void on_preview_predicate(kiln::gate::functions::preview::localProducer::tap_predicateResult::ModifyEvent& ev) {
    const uint32_t demand = g_producer_demand.load(std::memory_order_acquire);
    if (demand) {
        ev.active = static_cast<uint8_t>(kpreview::force_result(demand, ev.active));
        g_preview_refreshes.fetch_add(1, std::memory_order_release);  // the producer refreshes UI play data next
    }
}

bool copy_preview_bytes(void* to, const void* from, size_t bytes) {
    std::memcpy(to, from, bytes);
    return true;
}
// Keep SEH in a leaf without C++ lock guards. This also guards lookup, not merely the final byte copy. A stale or
// unreadable singleton must not publish even a partial snapshot. No game pointer is cached beyond this call.
bool guarded_preview_inputs(const KilnApi* api, const kpreview::InputLayout& layout, uint64_t sequence, kpreview::Inputs* out) {
    __try {
        const uintptr_t world = api->world(KILN_WORLD_CLIENT);
        constexpr char name[] = "G38UiPlayData";
        const uintptr_t play = world ? api->singleton(world, KilnStr{name, sizeof name - 1}) : 0;
        return play && kpreview::copy_inputs(reinterpret_cast<const void*>(play), layout.bytes, layout, sequence, out, &copy_preview_bytes);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out = {};
        return false;
    }
}

bool preview_constant(const KilnApi* api, const char* name, uint32_t* out) {
    int64_t value = 0;
    if (api->constant(KilnStr{name, std::strlen(name)}, &value) != KILN_OK || value < 0 ||
        static_cast<uint64_t>(value) > std::numeric_limits<uint32_t>::max()) return site_missing(name);
    *out = static_cast<uint32_t>(value);
    return true;
}
bool preview_symbol(const KilnApi* api, const char* name, uintptr_t* out) {
    *out = 0;
    return (api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out) || site_missing(name);
}

// The executable's identity: a game client. False with the reason in g_cap_build_why.
bool preview_client_build(const KilnApi* api, KilnBuildInfo* build) {
    *build = {};
    build->size = sizeof *build;
    g_cap_build_why[0] = 0;
    if (!api->build_info || api->build_info(build) != KILN_OK) {
        std::snprintf(g_cap_build_why, sizeof g_cap_build_why, "the character preview's executable identity could not be read (KilnApi.build_info)");
        return false;
    }
    if (build->side != KILN_SIDE_CLIENT) {
        g_cap_client = false;
        std::snprintf(g_cap_build_why, sizeof g_cap_build_why, "the character preview draws only in a game client executable");
        return false;
    }
    return true;
}

// Signature resolution can succeed on an unmeasured executable under the runtime's "any" policy. This bridge also
// relies on lifetime contracts read off each measured executable (two engine frames in flight and the frame begin's
// wait, the graphics and present queue, the render-graph owner's fixed texture table, Render's terminal layout), so the
// whole image must be one Kiln measured before even the producer hook goes in, not merely one whose .text has the names.
// Those builds and the values measured on each are sigdb data (ui.character_preview_backend's "qualification", checked
// against each exe by character_preview_sigdb_test.py); the core answers whether this exe is one of them
// (sigdb::qualified through KilnApi.feature "qualified/<feature>": on, not held, and measured). Nothing about a build
// is compiled in here.
bool preview_qualified_build(const KilnApi* api, const KilnBuildInfo& build) {
    constexpr char qualified[] = "qualified/ui.character_preview_backend";
    if (api->feature(KilnStr{qualified, sizeof qualified - 1})) return true;
    std::snprintf(g_cap_build_why, sizeof g_cap_build_why,
                  "the character preview is measured only on the client builds its sigdb definition names; this executable "
                  "(%.8s) is not one of them",
                  build.exe_sha256);
    return false;
}

bool preview_inputs_install(const KilnApi* api, const KilnGateFunctionsApi* gf_api, KilnOwner owner, const KilnBuildInfo& build) {
    namespace gf = kiln::gate::functions;
    constexpr char feature[] = "ui.character_preview_backend";
    constexpr char label[] = "preview/PredicateResult";
    if (!api->feature || !api->symbol || !api->constant || !api->feature(KilnStr{feature, sizeof feature - 1})) {
        // the feature's own row says which name failed (sigdb), or that a policy holds it
        KilnCapRow row{};
        row.size = sizeof row;
        if (g_caps && g_caps->find && g_caps->find(KilnStr{feature, sizeof feature - 1}, &row) == KILN_OK && row.text.ptr && row.text.len)
            std::snprintf(g_cap_sites_why, sizeof g_cap_sites_why, "%.*s", static_cast<int>(row.text.len), row.text.ptr);
        else std::snprintf(g_cap_sites_why, sizeof g_cap_sites_why, "off on this build");
        return false;
    }
    if (!preview_qualified_build(api, build)) return false;
    if (!gf::preview::localProducer::tap_predicateResult::is_resolved(gf_api)) return site_missing(label);
    kpreview::InputLayout layout;
    uint32_t prefix_bytes = 0;
    if (!preview_constant(api, "preview/play.prefix", &layout.prefix) || !preview_constant(api, "preview/play.prefix_mask", &layout.prefix_mask) ||
        !preview_constant(api, "preview/play.selection_mask", &layout.selection_mask) || !preview_constant(api, "preview/play.hair_color", &layout.hair_color) ||
        !preview_constant(api, "preview/play.beard_color", &layout.beard_color) || !preview_constant(api, "preview/play.setup", &layout.setup) ||
        !preview_constant(api, "preview/play.prefix_bytes", &prefix_bytes)) return false;
    layout.bytes = kpreview::layout_end(layout);  // the part of the play data read: this build's offsets decide it
    if (prefix_bytes != kpreview::kPrefixBytes || !kpreview::valid_input_layout(layout)) return site_missing("the UI play-data layout");
    g_cap_sites = true;  // so far: the backend's own names come next (preview_backend_resolve)
    auto& pred = preview_gf_subs().predicate;
    if (!pred) {
        pred = gf::preview::localProducer::tap_predicateResult::modify<&on_preview_predicate>(gf_api, owner, 0, 0, label);
        if (!pred) {
            if (api->log) {
                char msg[160];
                std::snprintf(msg, sizeof msg, "preview: subscribing preview.localProducer#predicateResult via kiln.gate.functions failed (%d)",
                              static_cast<int>(pred.status()));
                api->log(owner, KILN_LOG_WARN, KilnStr{msg, std::strlen(msg)});
            }
            return false;
        }
    }
    g_preview_inputs = layout;
    return true;
}

bool seh_copy(void* to, uintptr_t from, size_t bytes);

// Only the return site of render_equipment_models_ag2 carries this exact context and a 24-selection array.
// Borrow everything synchronously on the ECS worker that resolved it. The caller's buffers remain untouched.
namespace subject {
namespace gf = kiln::gate::functions;
using Event = gf::visuals::resolveEquipmentVisuals::AfterEvent;
struct HierarchyField {
    uint32_t type = 0;
    uint64_t offset = 0;
    bool resolve(const KilnTypesApi* types, std::string_view name) {
        uint32_t size = 0;
        if (!kiln::game_enum::field(types, name, "hierarchy", &offset, &size) || size != sizeof(kpreview::Guid)) return false;
        const auto* ty = types->type_by_name({name.data(), name.size()});
        KilnTypeInfo info{};
        info.size = sizeof info;
        if (!ty || types->type_info(ty, &info) != KILN_OK || !info.hash ||
            info.type_size < size || offset > info.type_size - size) return false;
        type = info.hash;
        return true;
    }
};
struct Layout {
    uintptr_t caller = 0;
    uint32_t setup = 0, items = 0, presets = 0, hair = 0, beard = 0, count = 0, stride = 0, color_flag = 0;
    uint32_t storage_kind = 0, entity_map = 0, record_id = 0;
    uint32_t h_render_equipment = 0, h_character_setup = 0, h_slot_selection = 0;
    const KilnAssetsApi* assets = nullptr;
    HierarchyField model, graph;
} layout;
kpreview::Guid animation{};
const KilnWorldApi* world = nullptr;  // recording side only, under g_preview_mu
std::atomic<bool> observer_lost{false};

enum class Equipped : uint8_t { Yes, No, Gone, Unknown };

// Read only the resident resource's reflected hierarchy GUID on the recording thread. Do not
// retain asset pointers or assume every modded selection uses the stock character skeleton.
bool hierarchy(const HierarchyField& field, const kpreview::Guid& id, kpreview::Guid& out) {
    KilnAssetKey key{};
    std::memcpy(key.guid, id.data(), sizeof key.guid);
    key.type = field.type;
    const void* data = nullptr;
    size_t len = 0;
    if (layout.assets->resource_data(&key, &data, &len) != KILN_OK || !data ||
        !kpreview::input_range(len, field.offset, out.size())) return false;
    return seh_copy(out.data(), reinterpret_cast<uintptr_t>(data) + field.offset, out.size());
}

kpreview::Core::Source check_models(const kpreview::Inputs& in, kpreview::ModelState& models) {
    using Source = kpreview::Core::Source;
    kpreview::Guid rig{};
    if (!hierarchy(layout.graph, animation, rig) || !kpreview::initialized(rig)) return Source::Missing;
    models.hair = in.hair_color != 0;
    models.beard = in.beard_color != 0;
    for (uint32_t i = 0; i < layout.count; ++i) {
        if (in.selection_mask & (uint32_t{1} << i)) continue;
        // Update loads the primary and optional second model from the first two GUIDs of a slot.
        const auto* slot = in.prefix.data() + i * layout.stride;
        if (slot[layout.color_flag]) models.colors |= uint32_t{1} << i;
        for (size_t n = 0; n < 2; ++n) {
            kpreview::Guid id{}, model_rig{};
            std::memcpy(id.data(), slot + n * id.size(), id.size());
            if (!kpreview::initialized(id)) break;
            if (n) models.secondary[i] = id;
            if (!hierarchy(layout.model, id, model_rig)) return Source::Missing;
            if (kpreview::initialized(model_rig) && model_rig != rig) return Source::Incompatible;
        }
    }
    return Source::Ready;
}

bool set_subject_why(uint32_t reason, const char* text) {
    g_cap_subject_reason = reason;
    std::snprintf(g_cap_subject_why, sizeof g_cap_subject_why, "%s", text ? text : "");
    return false;
}

// A zero-capacity request verifies the ref and returns per-component presence even on BUFFER_TOO_SMALL.
// The component set is immutable for a layout stamp, so pay for this only on open or a layout change.
Equipped check_equipped(const KilnObjectRef& ref) {
    const KilnEcsSnapshotSpec specs[3] = {
        {layout.h_render_equipment, 0},
        {layout.h_character_setup, 0},
        {layout.h_slot_selection, 0},
    };
    uint32_t required = 0;
    uint32_t presence[3] = {};
    const auto rc = world->ecs_snapshot_many(g_preview_owner, &ref, specs, 3, nullptr, 0, &required, presence);
    if (rc == KILN_ERR_NOT_FOUND) return Equipped::Gone;
    if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) return Equipped::Unknown;
    for (uint32_t p : presence) {
        if (p == KILN_ECS_ABSENT) return Equipped::No;
        if (p != KILN_ECS_OK) return Equipped::Unknown;
    }
    return Equipped::Yes;
}

KilnResult read_template(const KilnObjectRef& ref, const KilnObjectInfo& info, kpreview::TemplateIdentity& out) {
    out = {};
    out.has_template = (info.flags & KILN_OBJECT_HAS_TEMPLATE) != 0;
    return out.has_template ? world->ecs_template_uuid(g_preview_owner, &ref, out.uuid.data()) : KILN_OK;
}

// The client's record generation is a parent id. Two occupants can have the same parent AND template
// between recording stages. Observe the two map boundaries used by kiln.world, but for client storage
// only. The callbacks invalidate matching requests without calling the renderer or touching the server ledger.
void invalidate_subject(uintptr_t storage, uintptr_t key) {
    uint8_t kind = 0;
    if (!storage || !seh_copy(&kind, storage + layout.storage_kind, sizeof kind)) {
        g_subjects.invalidate(0);
        return;
    }
    if (kind != KILN_WORLD_CLIENT) return;
    KilnEntity id = 0;
    if (!key || !seh_copy(&id, key, sizeof id)) id = 0;
    g_subjects.invalidate(id);
}
void before_retire(const gf::world::entityRetire::BeforeEvent& ev) {
    if (!g_subjects.watching()) return;
    const auto record = reinterpret_cast<uintptr_t>(ev.record);
    invalidate_subject(reinterpret_cast<uintptr_t>(ev.storage), record ? record + layout.record_id : 0);
}
void before_insert(const gf::world::entityMapEmplace::BeforeEvent& ev) {
    if (!g_subjects.watching()) return;
    const auto map = reinterpret_cast<uintptr_t>(ev.map);
    invalidate_subject(map > layout.entity_map ? map - layout.entity_map : 0, reinterpret_cast<uintptr_t>(ev.key));
}
void observer_disabled(KilnHandle) {
    observer_lost.store(true, std::memory_order_release);
    g_subjects.invalidate(0);
    g_cap_dirty.store(true, std::memory_order_release);
}

bool current(const Event& ev, KilnEntity& id) {
    __try {
        auto* ctx = *static_cast<void* const*>(ev.params);
        if (!ctx) return false;
        const auto r = gf::world::currentEntityId::call(g_preview_owner, ctx, &id);
        if (!r.ok()) return false;
        if (r.value && r.value != &id) std::memcpy(&id, r.value, sizeof id);
        return id != 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool snapshot(const Event& ev, kpreview::Inputs& out) {
    __try {
        struct Span { const void* selections; size_t count; } span{};
        std::memcpy(&span, ev.outSlots, sizeof span);
        if (!span.selections || span.count != layout.count) return false;
        const auto* params = static_cast<const uint8_t*>(ev.params);
        const uint8_t* setup = nullptr;
        void *items = nullptr, *presets = nullptr;
        std::memcpy(&setup, params + layout.setup, sizeof setup);
        std::memcpy(&items, params + layout.items, sizeof items);
        std::memcpy(&presets, params + layout.presets, sizeof presets);
        if (!setup || !items || !presets) return false;
        out.gender = *setup;
        if (out.gender > 1) return false; // no stock character rig for this setup
        std::memcpy(&out.hair_color, setup + layout.hair, sizeof out.hair_color);
        std::memcpy(&out.beard_color, setup + layout.beard, sizeof out.beard_color);
        std::memcpy(&out.prefix_mask, ev.optOutBlendMask, sizeof out.prefix_mask);
        std::memcpy(&out.selection_mask, ev.inOutHideMask, sizeof out.selection_mask);
        // Like LocalProducer, consume the filled records even if individual item lookups missed. A call
        // failure, or no populated primary model GUID in any slot (PrefixInit writes 1.0f defaults), cannot publish.
        const auto r = gf::preview::appearancePrefix::call(g_preview_owner, out.prefix.data(), &out.prefix_mask,
                                                             setup, span.selections, items, presets);
        return r.ok() && kpreview::prefix_has_model(out.prefix, layout.count, layout.stride, out.selection_mask);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

void after(Event& ev) {
    const auto through = g_subjects.through();
    if (!through || ev.caller() != layout.caller || ev.cancelled() || ev.unwinding() ||
        !ev.params || !ev.outSlots || !ev.inOutHideMask || !ev.optOutBlendMask) return;
    KilnEntity id = 0;
    if (!current(ev, id) || !g_subjects.wanted(through, id)) return;
    alignas(16) kpreview::Inputs out{};
    // A missing program tick is tolerable. A completed resolve with no visible models supersedes the old picture.
    g_subjects.publish(through, id, snapshot(ev, out) ? &out : nullptr);
}

bool install(const KilnApi* api, const KilnGateFunctionsApi* gf_api, KilnOwner owner) {
    constexpr char equipment[] = "ui.character_preview_subject_inputs";
    constexpr char qualified[] = "qualified/ui.character_preview_subject_inputs";
    g_cap_subject_reason = KILN_CAP_REASON_NONE;
    g_cap_subject_why[0] = 0;
    if (!api->feature || !api->feature(KilnStr{equipment, sizeof equipment - 1})) {
        KilnCapRow row{};
        row.size = sizeof row;
        if (g_caps && g_caps->find && g_caps->find(KilnStr{equipment, sizeof equipment - 1}, &row) == KILN_OK &&
            row.text.ptr && row.text.len) {
            g_cap_subject_reason = row.reason ? row.reason : static_cast<uint32_t>(KILN_CAP_REASON_SYMBOL_MISSING);
            std::snprintf(g_cap_subject_why, sizeof g_cap_subject_why, "%.*s", static_cast<int>(row.text.len), row.text.ptr);
            return false;
        }
        return set_subject_why(KILN_CAP_REASON_SYMBOL_MISSING, "ui.character_preview_subject_inputs is off on this client build");
    }
    if (!api->feature(KilnStr{qualified, sizeof qualified - 1}))
        return set_subject_why(KILN_CAP_REASON_POLICY,
                               "equipped character previews are measured only on the client builds ui.character_preview_subject_inputs names");
    const auto* w = static_cast<const KilnWorldApi*>(api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1},
                                                                  KILN_WORLD_VERSION));
    if (!w || w->header.size < offsetof(KilnWorldApi, entity_validate) + sizeof(w->entity_validate) ||
        !w->game_world_session || !w->capabilities || !w->entity_open || !w->entity_validate)
        return set_subject_why(KILN_CAP_REASON_SERVICE_MISSING, "kiln.world client entity reads are unavailable");
    if (w->header.size < offsetof(KilnWorldApi, ecs_template_uuid) + sizeof(w->ecs_template_uuid) ||
        !w->component_hash || !w->ecs_snapshot_many || !w->ecs_template_uuid)
        return set_subject_why(KILN_CAP_REASON_SERVICE_OLDER, "kiln.world lacks equipment or template reads");
    if (!gf::world::entityRetire::is_resolved(gf_api) || !gf::world::entityMapEmplace::is_resolved(gf_api))
        return set_subject_why(KILN_CAP_REASON_SYMBOL_MISSING, "the client entity lifetime sites did not resolve");
    if (!gf::preview::appearancePrefix::is_resolved(gf_api) ||
        !gf::world::currentEntityId::is_resolved(gf_api) || !gf::visuals::resolveEquipmentVisuals::is_resolved(gf_api))
        return set_subject_why(KILN_CAP_REASON_SYMBOL_MISSING, "the equipped character resolver symbols did not resolve");
    auto& subs = preview_gf_subs();
    if (subs.subject) return world == w && !observer_lost.load(std::memory_order_acquire);
    Layout k{};
    k.assets = static_cast<const KilnAssetsApi*>(api->service({KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1},
                                                              KILN_ASSETS_VERSION));
    if (!k.assets || k.assets->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof(k.assets->resource_data) ||
        !k.assets->resource_data)
        return set_subject_why(KILN_CAP_REASON_SERVICE_MISSING, "kiln.assets cannot read preview models");
    const auto* types = kiln::game_enum::types(api);
    if (!k.model.resolve(types, "keen::RenderModel") ||
        !k.graph.resolve(types, "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"))
        return set_subject_why(KILN_CAP_REASON_SYMBOL_MISSING, "kiln.types could not verify the preview skeleton fields");
    uint32_t base = 0, cursor = 0, flag = 0;
    if (!preview_symbol(api, "preview/SubjectResolveReturn", &k.caller) ||
        !preview_constant(api, "preview/subject.params", &base) || !preview_constant(api, "preview/subject.setup", &k.setup) ||
        !preview_constant(api, "preview/subject.items", &k.items) || !preview_constant(api, "preview/subject.presets", &k.presets) ||
        !preview_constant(api, "storage.kind", &k.storage_kind) ||
        !preview_constant(api, "spawn/storage.entity_map", &k.entity_map) || !k.entity_map ||
        !preview_constant(api, "spawn/record.id", &k.record_id) ||
        !preview_constant(api, "preview/selection.count", &k.count) ||
        !preview_constant(api, "preview/prefix.stride", &k.stride) || !k.count || k.count > 32 || k.stride < 2 * sizeof(kpreview::Guid) ||
        !preview_constant(api, "preview/prefix.base", &cursor) || !preview_constant(api, "preview/prefix.flag_disp", &flag) ||
        flag > INT8_MAX || uint64_t{cursor} + flag >= k.stride ||
        uint64_t{k.count} * k.stride != kpreview::kPrefixBytes ||
        k.setup <= base || k.items <= k.setup || k.presets <= k.items ||
        g_preview_inputs.hair_color < g_preview_inputs.setup || g_preview_inputs.beard_color < g_preview_inputs.setup)
        return set_subject_why(KILN_CAP_REASON_SYMBOL_MISSING, "the equipped character resolver layout did not match");
    k.setup -= base; k.items -= base; k.presets -= base;
    k.color_flag = cursor + flag;
    k.hair = g_preview_inputs.hair_color - g_preview_inputs.setup;
    k.beard = g_preview_inputs.beard_color - g_preview_inputs.setup;
    constexpr char render[] = "RenderEquipment", setup[] = "CharacterSetup", slots[] = "SlotSelection";
    k.h_render_equipment = w->component_hash({render, sizeof render - 1});
    k.h_character_setup = w->component_hash({setup, sizeof setup - 1});
    k.h_slot_selection = w->component_hash({slots, sizeof slots - 1});
    if (!k.h_render_equipment || !k.h_character_setup || !k.h_slot_selection)
        return set_subject_why(KILN_CAP_REASON_SERVICE_MISSING, "kiln.world could not identify the equipment components");
    layout = k;
    observer_lost.store(false, std::memory_order_release);
    auto retire = gf::world::entityRetire::before<&before_retire>(
        gf_api, owner, INT32_MIN, KILN_GF_SUB_CHECKED, "world/EntityRetire", &observer_disabled);
    auto insert = gf::world::entityMapEmplace::before<&before_insert>(
        gf_api, owner, INT32_MIN, KILN_GF_SUB_CHECKED, "world/EntityMapEmplace", &observer_disabled);
    if (!retire || !insert)
        return set_subject_why(KILN_CAP_REASON_FAULTED, "the client entity lifetime observers could not be installed");
    // After kiln.visuals finished any permitted equipment replacements in the very same selection array.
    auto sub = gf::visuals::resolveEquipmentVisuals::after<&after>(
        gf_api, owner, 100, 0, "preview/SubjectResolveReturn", &observer_disabled);
    if (!sub) return set_subject_why(KILN_CAP_REASON_FAULTED, "the equipped character resolver hook could not be installed");
    subs.retire = std::move(retire);
    subs.insert = std::move(insert);
    subs.subject = std::move(sub);
    world = w;
    return true;
}
}  // namespace subject

void preview_sync() {
    // kiln.client.state is an any-thread immutable snapshot, never a direct engine call. No timer, tick subscription,
    // preview render or allocation exists when no preview is requested; the hooks only load an atomic then.
    if (!g_preview_client) return;
    KilnClientState s{}; s.size = sizeof s;
    // a read kiln.client cannot answer (KILN_ERR_UNAVAILABLE after Kiln's tick faulted) is no world, as the menu is
    const bool answered = g_preview_client->state(&s) == KILN_OK;
    const bool in_world = answered && (s.session == KILN_SESSION_HOST || s.session == KILN_SESSION_REMOTE);
    g_previews.bind(in_world ? s.client_session : 0, in_world ? s.local_player : 0, in_world ? s.generation : 0);
    update_preview_demand();
}

// g_preview_mu held. Main/client thread only. A fresh, completely owned copy under SEH; false leaves it empty.
bool snapshot_locked(kpreview::Inputs* out) {
    *out = {};
    if (!g_preview_local_live.load(std::memory_order_acquire)) return false;
    const auto* api = g_preview_api;
    if (!g_preview_inputs_ready || !api || api->size < offsetof(KilnApi, on_world_thread) + sizeof(api->on_world_thread) ||
        !api->on_world_thread || !api->on_world_thread(KILN_WORLD_CLIENT) || !api->world || !api->singleton) return false;
    preview_sync();
    if (!g_preview_local_live.load(std::memory_order_acquire)) return false;
    const uint64_t next = g_preview_copy_sequence + 1;
    if (!guarded_preview_inputs(api, g_preview_inputs, next, out)) return false;
    g_preview_copy_sequence = next;
    return true;
}

// ---------------- step 2c: the engine backend ----------------
// What sigdb found for this build (on_ready, before the game's entry point). Offsets are unsigned displacements.
struct PreviewSites {
    uintptr_t factory_size = 0, ui_context = 0;
    uintptr_t vulkan_vtable = 0;  // step 3: the Vulkan backend's vtable
    int32_t context = 0;  // the frame context's RBP displacement (-0x38)
    uint32_t app_options = 0, app_client_host = 0, client_host_client = 0, client_ready = 0, client_started = 0,
             client_preview = 0, client_time = 0, client_time_prev = 0, client_resources = 0, client_renderer = 0,
             client_shared = 0, client_color_helper = 0, app_target_renderer = 0, ui_bundle = 0, slot_bundle = 0,
             bundle_full = 0, ui_resource_slot = 0, resources_directory = 0, resources_scene = 0, resources_post = 0,
             target_flags = 0, target_usage = 0, instance_recorded = 0,
             instance_scene = 0, instance_resource = 0, scene_flags = 0, scene_auto_size = 0, scene_size = 0,
             scene_view = 0, view_picture = 0,
             renderer_max_scenes = 0, renderer_max_views = 0;
    // step 3: reference -> texture -> VkImage (sigdb preview/owner.*, device.backend, backend.vulkan, vulkan.device,
    // texture.*)
    uint32_t owner_device = 0, owner_textures = 0, device_backend = 0, backend_vulkan = 0, vulkan_device = 0,
             texture_width = 0, texture_height = 0, texture_layers = 0, texture_type = 0, texture_format = 0,
             texture_samples = 0, texture_mips = 0, texture_usage = 0, texture_image = 0, format_max = 0;
    float degrees_to_radians = 0.0f;
    // since 0.2.0-dev.32.16: the stock factory call's config and result and the stock target description, laid out as
    // this build's code lays them out (sigdb preview/factory.*, preview/target.*; character_preview_backend.h)
    kpreview::FactoryLayout factory_layout;
    kpreview::TargetLayout target_layout;
};
PreviewSites g_sites;
// Kiln's copies of the stock blocks, with room to spare: what this build's code uses (26430625 to 27093864: the config
// through +0x28, the result through +0x10, the description through +0x2e) is captured and checked to fit at install.
constexpr size_t kConfigRoom = 0x30;  // kiln-game-value: sigdb preview/factory.flag (the config's last field; checked to fit)
constexpr size_t kResultRoom = 0x20;  // kiln-game-value: sigdb preview/factory.made (the result's last field; checked to fit)
constexpr size_t kTargetRoom = 0x30;  // kiln-game-value: sigdb preview/target.zero_b1 (the description's last store; checked to fit)

// ---- guarded game memory reads/writes (no C++ objects with destructors in these frames: __try) ----
bool seh_ptr(uintptr_t at, uintptr_t* out) {
    __try {
        *out = *reinterpret_cast<const uintptr_t*>(at);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out = 0;
        return false;
    }
}
bool seh_copy(void* to, uintptr_t from, size_t bytes) {
    __try {
        std::memcpy(to, reinterpret_cast<const void*>(from), bytes);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_write_u8(uintptr_t at, uint8_t value) {
    __try {
        *reinterpret_cast<uint8_t*>(at) = value;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_read_u8(uintptr_t at, uint8_t* out) {
    __try {
        *out = *reinterpret_cast<const uint8_t*>(at);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// Sets bits in a 32-bit word of game memory.
bool seh_set_u32(uintptr_t at, uint32_t bits) {
    __try {
        *reinterpret_cast<uint32_t*>(at) |= bits;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool seh_promote_scene_pool(uintptr_t config, uint32_t max_scenes_off, uint32_t max_views_off,
                            uint32_t* before_out, kpreview::ScenePoolBudget* budget_out) {
    *before_out = 0;
    *budget_out = {};
    __try {
        auto* scenes_ptr = reinterpret_cast<uint32_t*>(config + max_scenes_off);
        const auto* views_ptr = reinterpret_cast<const uint32_t*>(config + max_views_off);
        const uint32_t cur = *scenes_ptr;
        const uint32_t views = *views_ptr;
        const kpreview::ScenePoolBudget budget = kpreview::plan_scene_pool_promotion(cur, views);
        if (budget.changed) *scenes_ptr = budget.target;
        *before_out = cur;
        *budget_out = budget;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *before_out = 0;
        *budget_out = {};
        return false;
    }
}

// Step 3: reference -> render-graph owner's texture -> the Vulkan backend's texture object (character_preview_sigdb_test.py
// INSTRUCTIONS_3). vtable_ok: the owner's device's backend is the Vulkan backend (its vtable). Reads only.
bool seh_texture(const PreviewSites& s, const kpreview::ImageRef& ref, kpreview::TextureFacts* f, bool* vtable_ok) {
    __try {
        *vtable_ok = false;
        const uintptr_t owner = static_cast<uintptr_t>(ref.lo);
        const auto index = static_cast<uint32_t>(ref.hi);
        if (!owner || (index & 0x0f000000u) || index > 0xffffu) return true;  // an allocate reference: a u16, no flags
        const uintptr_t device = *reinterpret_cast<const uintptr_t*>(owner + s.owner_device);
        const uintptr_t backend = device ? *reinterpret_cast<const uintptr_t*>(device + s.device_backend) : 0;
        if (!backend || *reinterpret_cast<const uintptr_t*>(backend) != s.vulkan_vtable) return true;
        *vtable_ok = true;
        f->device = *reinterpret_cast<const uint64_t*>(backend + s.backend_vulkan + s.vulkan_device);
        const uintptr_t table = *reinterpret_cast<const uintptr_t*>(owner + s.owner_textures);
        const uintptr_t texture = table ? *reinterpret_cast<const uintptr_t*>(table + 8 * static_cast<uintptr_t>(index)) : 0;
        if (!texture) return true;
        const auto* t = reinterpret_cast<const uint8_t*>(texture);
        std::memcpy(&f->image, t + s.texture_image, 8);
        std::memcpy(&f->width, t + s.texture_width, 4);
        std::memcpy(&f->height, t + s.texture_height, 4);
        uint16_t layers = 0;
        std::memcpy(&layers, t + s.texture_layers, 2);
        f->layers = layers;
        f->type = t[s.texture_type];
        f->format = t[s.texture_format];
        f->samples = t[s.texture_samples];
        f->mips = t[s.texture_mips];
        f->usage = t[s.texture_usage];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *f = {};
        return false;
    }
}

// The client's functions, each under its guard. A read of C's fields that faults is the engine's refusal (failed),
// not a fault of a call; a call that faults turns the backend off.
struct GameEngine final : kpreview::Engine {
    using Call = kpreview::Call;
    Call create(uintptr_t client, uintptr_t* preview) override {
        *preview = 0;
        const auto& s = g_sites;
        uintptr_t allocator = 0, resources = 0, renderer = 0, shared = 0, color_helper = 0;
        uint64_t size = 0;
        if (!seh_ptr(client, &allocator) || !seh_ptr(client + s.client_resources, &resources) ||
            !seh_ptr(client + s.client_renderer, &renderer) || !seh_ptr(client + s.client_shared, &shared) ||
            !seh_ptr(client + s.client_color_helper, &color_helper) || !seh_copy(&size, s.factory_size, 8))
            return Call::failed;
        if (!allocator || !resources || !renderer || !color_helper) return Call::failed;
        // the config and the result where this build's stock call has them (s.factory_layout, checked at install)
        const kpreview::FactoryLayout& l = s.factory_layout;
        alignas(16) uint8_t config[kConfigRoom];
        kpreview::fill_factory_config(config, sizeof config, l, resources, renderer, shared, color_helper, size);
        alignas(16) uint8_t result[kResultRoom] = {};
        if (!kiln::gate::functions::preview::factory::call(
                 preview_gf_api(), g_preview_owner, result, reinterpret_cast<void*>(allocator), config)
                 .ok())
            return Call::faulted;
        uintptr_t made = 0;
        std::memcpy(&made, result + l.made, sizeof made);
        if (result[l.status] != 0 || !made) return Call::failed;  // status 0x4f etc.: the factory's own refusal
        // The factory leaves the preview's 3D scene without a size: it takes the stock FactorySize, (0, 0), and the game
        // sizes ITS preview from its window-resize handlers, which never see this one. Without a size the scene has no
        // picture targets and the inner recorder returns without drawing, every frame (kiln#430). With the auto-size flag
        // the recorder sizes the scene to the target it is handed, at the first frame and after every resize (and a
        // scene of another size is no longer a fatal error).
        uintptr_t scene = 0;
        if (!seh_ptr(made + s.instance_scene, &scene) || !scene || !seh_set_u32(scene + s.scene_flags, s.scene_auto_size))
            return Call::faulted;
        *preview = made;
        return Call::ok;
    }
    Call destroy(uintptr_t client, uintptr_t preview) override {
        uintptr_t allocator = 0;
        if (!seh_ptr(client, &allocator) || !allocator) return Call::failed;
        return kiln::gate::functions::preview::destroy::call(
                   preview_gf_api(), g_preview_owner, reinterpret_cast<void*>(allocator), reinterpret_cast<void*>(preview))
                   .ok()
                   ? Call::ok
                   : Call::faulted;
    }
    Call allocate(uintptr_t app, uint32_t width, uint32_t height, kpreview::ImageRef* out) override {
        *out = {};
        const auto& s = g_sites;
        namespace gf = kiln::gate::functions;
        const KilnGateFunctionsApi* gf_api = preview_gf_api();
        uintptr_t renderer = 0;
        if (!seh_ptr(app + s.app_target_renderer, &renderer) || !renderer) return Call::failed;
        const auto owner_res = gf::preview::renderGraphOwner::call(gf_api, g_preview_owner, reinterpret_cast<void*>(renderer));
        if (!owner_res.ok()) return Call::faulted;
        const auto fmt_res = gf::preview::imageFormat::call(gf_api, g_preview_owner, reinterpret_cast<void*>(renderer));
        if (!fmt_res.ok()) return Call::faulted;
        if (!owner_res.value) return Call::failed;
        // The stock target description (0x140858710+0xdc..+0x117) where this build's stock call lays it out
        // (s.target_layout, checked at install), at Kiln's size: depth 1, the stock flags, byte 1, the renderer's format
        // and usage 0x4c (no transfer source).
        alignas(8) uint8_t d[kTargetRoom];
        kpreview::fill_target_description(d, sizeof d, s.target_layout, width, height, 1, s.target_flags, 1, fmt_res.value,
                                          static_cast<uint16_t>(s.target_usage));
        alignas(16) uint8_t scratch[16] = {};
        const auto alloc_res = gf::preview::imageAllocate::call(gf_api, g_preview_owner, scratch, owner_res.value, d);
        if (!alloc_res.ok()) return *out = {}, Call::faulted;
        if (alloc_res.value && !seh_copy(out, reinterpret_cast<uintptr_t>(alloc_res.value), sizeof *out))
            return *out = {}, Call::faulted;
        return out->lo ? Call::ok : Call::failed;
    }
    Call release(uintptr_t app, kpreview::ImageRef* ref) override {
        const auto& s = g_sites;
        namespace gf = kiln::gate::functions;
        const KilnGateFunctionsApi* gf_api = preview_gf_api();
        uintptr_t renderer = 0;
        if (!seh_ptr(app + s.app_target_renderer, &renderer) || !renderer) return Call::failed;
        const auto owner_res = gf::preview::renderGraphOwner::call(gf_api, g_preview_owner, reinterpret_cast<void*>(renderer));
        if (!owner_res.ok()) return Call::faulted;
        if (!owner_res.value) return Call::failed;
        return gf::preview::imageRelease::call(gf_api, g_preview_owner, owner_res.value, ref).ok() ? Call::ok : Call::faulted;
    }
    Call update(uintptr_t preview, const kpreview::Options& options, int64_t now, int64_t elapsed) override {
        return kiln::gate::functions::preview::update::call(
                   preview_gf_api(), g_preview_owner, reinterpret_cast<void*>(preview), options.data(), now, elapsed)
                   .ok()
                   ? Call::ok
                   : Call::faulted;
    }
    Call render(uintptr_t preview, const kpreview::ImageRef& target, uintptr_t context, const kpreview::Options& options) override {
        kpreview::ImageRef copy = target;  // the stock caller passes a copy of its reference (RecordFrame+0x462)
        // Render's resource/revision early exits leave this byte unchanged. It is only an output (Factory clears it;
        // Render+0x6f0..+0x6f9 sets it iff the inner recorder returned 0x7ff). Reset Kiln's OWN instance so a previous
        // success cannot certify a skipped render, then inspect this call's result. ImagePending is allocation only.
        // The mark tells a Render that left early from one whose recorder ran; the game never reads the byte.
        if (!seh_write_u8(preview + g_sites.instance_recorded, kRecorderNotReached)) return Call::faulted;
        uint32_t before = 0, after = 0;
        const bool counted = picture_index(preview, &before);
        if (!kiln::gate::functions::preview::render::call(
                 preview_gf_api(), g_preview_owner, reinterpret_cast<void*>(preview), &copy, 0,
                 reinterpret_cast<void*>(context), options.data())
                 .ok())
            return Call::faulted;
        uint8_t done = 0;
        if (!seh_read_u8(preview + g_sites.instance_recorded, &done)) return Call::faulted;
        // 0x7ff is eleven bits, and only the first says "the picture is drawn". The others say that nothing is left to
        // load or warm up, partly for the whole renderer: they can stay clear for as long as the world streams. The game
        // reads the byte nowhere and shows its own preview from the first frame, so Kiln shows a picture once it is
        // drawn (kiln#430). The drawing sign is the view's picture index: SceneRender flips it (0/1) after its last
        // early exit and always draws from there; before it, the target is only cleared.
        if (done == 0 && counted && picture_index(preview, &after) && after != before) done = kRecorderDrawn;
        uintptr_t scene = 0;
        uint64_t size = 0;
        uint32_t resource = 0;
        if (seh_ptr(preview + g_sites.instance_scene, &scene) && scene) seh_copy(&size, scene + g_sites.scene_size, 8);
        seh_copy(&resource, preview + g_sites.instance_resource, 4);
        g_diag_scene_size.store(size, std::memory_order_relaxed);
        g_diag_scene_resource.store(resource, std::memory_order_relaxed);
        g_diag_recorder.store(done, std::memory_order_relaxed);
        return done == 1 || done == kRecorderDrawn ? Call::ok : Call::failed;
    }
    // The view of the preview's own scene and the index of the picture it draws next (read only).
    static bool picture_index(uintptr_t preview, uint32_t* out) {
        uintptr_t scene = 0, view = 0;
        return seh_ptr(preview + g_sites.instance_scene, &scene) && scene && seh_ptr(scene + g_sites.scene_view, &view) &&
               view && seh_copy(out, view + g_sites.view_picture, 4);
    }
    Call published(const kpreview::ImageRef& target, kpreview::PublishedTarget* out) override {
        namespace gf = kiln::gate::functions;
        const KilnGateFunctionsApi* gf_api = preview_gf_api();
        const auto pend_res = gf::preview::imagePending::call(gf_api, g_preview_owner, &target);
        if (!pend_res.ok()) return Call::faulted;
        if (pend_res.value) return Call::failed;
        const auto sz_res = gf::preview::imageSize::call(gf_api, g_preview_owner, &target);
        if (!sz_res.ok()) return Call::faulted;
        const auto fmt_res = gf::preview::imageFormatOf::call(gf_api, g_preview_owner, &target);
        if (!fmt_res.ok()) return Call::faulted;
        out->width = static_cast<uint32_t>(sz_res.value);
        out->height = static_cast<uint32_t>(sz_res.value >> 32);
        out->format = fmt_res.value;
        g_diag_format.store(out->format, std::memory_order_relaxed);
        return Call::ok;
    }
    Call texture(const kpreview::ImageRef& target, kpreview::TextureFacts* out, const char** why) override {
        *out = {};
        bool vulkan = false;
        if (!seh_texture(g_sites, target, out, &vulkan)) {
            *out = {};
            *why = "the preview target's Vulkan image could not be read";
            return Call::failed;  // a read, not a call: the engine's refusal
        }
        if (!vulkan) {
            *why = "the game's graphics device for the preview target is not its Vulkan backend";
            return Call::failed;
        }
        return Call::ok;
    }
};
GameEngine g_engine;

// The overlay's external textures (vk.cpp). The view is Kiln's own: 2D, the engine format (= VkFormat), identity
// swizzle, the one mip level and layer; sampled in SHADER_READ_ONLY_OPTIMAL, where Render leaves its target (r167c).
struct OverlayBridge final : kpreview::Bridge {
    uint64_t add(const kpreview::TextureFacts& f) override {
        VkImageViewCreateInfo vi{};
        vi.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        vi.image = reinterpret_cast<VkImage>(f.image);
        vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vi.format = static_cast<VkFormat>(f.format);
        vi.components = {VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY, VK_COMPONENT_SWIZZLE_IDENTITY,
                         VK_COMPONENT_SWIZZLE_IDENTITY};
        vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
        return kui::vk::register_external_image(vi.image, vi, vi.format, VkExtent2D{f.width, f.height},
                                                VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL, reinterpret_cast<VkDevice>(f.device));
    }
    void release(uint64_t texture) override { kui::vk::release_external(texture); }
    uint32_t state(uint64_t texture, char (*why)[112]) override { return static_cast<uint32_t>(kui::vk::external_state(texture, why)); }
    bool idle(uint64_t texture) override { return kui::vk::external_idle(texture); }
    bool gone(uint64_t texture) override { return kui::vk::external_gone(texture); }
};
static_assert(static_cast<uint32_t>(kui::vkext::State::pending) == kpreview::kTexPending &&
              static_cast<uint32_t>(kui::vkext::State::ready) == kpreview::kTexReady &&
              static_cast<uint32_t>(kui::vkext::State::failed) == kpreview::kTexFailed &&
              static_cast<uint32_t>(kui::vkext::State::dropped) == kpreview::kTexDropped);
OverlayBridge g_bridge;
kpreview::Backend* g_backend = nullptr;  // process lifetime once attached (never destroyed: no implicit release)
struct SelectContext {
    const kpreview::Inputs* local = nullptr;
    bool local_ready = false;
    bool render_ready = false;
};
kpreview::Core::Source select_preview_inputs(KilnHandle handle, void* ctx_ptr) {
    using Source = kpreview::Core::Source;
    const auto* sel = static_cast<const SelectContext*>(ctx_ptr);
    KilnObjectRef ref{};
    kpreview::Inputs resolved{};
    kpreview::TemplateIdentity tmpl{};
    if (!g_subjects.read(handle, ref, resolved, tmpl, sel->render_ready)) {
        if (!sel->local_ready || !sel->render_ready) return Source::Skip;
        g_backend->set_inputs(*sel->local);
        return Source::Ready;
    }
    if (!ref.entity || !subject::world || subject::observer_lost.load(std::memory_order_acquire)) return Source::Ended;
    const auto* world = subject::world;
    KilnObjectInfo info{};
    info.size = sizeof info;
    auto rc = world->entity_validate(g_preview_owner, &ref, &info);
    const bool layout_changed = info.status == KILN_ECS_STALE;
    if (layout_changed) {
        // A component addition can change the archetype without replacing the actor. Reopen only that case.
        if (info.session != ref.session || info.generation != ref.generation ||
            !info.layout_stamp || info.layout_stamp == ref.layout_stamp) return Source::Ended;
        KilnObjectRef fresh{};
        rc = world->entity_open(g_preview_owner, ref.reload_epoch, KILN_WORLD_CLIENT, ref.session, ref.entity, &fresh);
        if (rc == KILN_ERR_NOT_FOUND) return Source::Ended;
        if (rc != KILN_OK) return Source::Waiting;
        if (fresh.entity != ref.entity || fresh.world_kind != ref.world_kind || fresh.reload_epoch != ref.reload_epoch ||
            fresh.session != ref.session || fresh.generation != ref.generation) return Source::Ended;
        ref = fresh;
        info = {};
        info.size = sizeof info;
        rc = world->entity_validate(g_preview_owner, &ref, &info);
    }
    if (info.status == KILN_ECS_ABSENT || info.status == KILN_ECS_STALE) return Source::Ended;
    if (rc != KILN_OK || info.status != KILN_ECS_OK || !(info.flags & KILN_OBJECT_ALIVE)) return Source::Waiting;
    kpreview::TemplateIdentity current{};
    rc = subject::read_template(ref, info, current);
    if (rc == KILN_ERR_NOT_FOUND) return Source::Ended;
    if (rc != KILN_OK) return Source::Waiting;
    if (current != tmpl) return Source::Ended;
    if (layout_changed) {
        const auto eq = subject::check_equipped(ref);
        if (eq == subject::Equipped::No || eq == subject::Equipped::Gone) return Source::Ended;
        if (eq == subject::Equipped::Unknown) return Source::Waiting;
    }
    kpreview::ModelState models{};
    const auto source = !resolved.sequence ? Source::Missing : !sel->render_ready ? Source::Skip : subject::check_models(resolved, models);
    bool reset = false;
    if (!g_subjects.confirm(handle, ref, source == Source::Ready ? &models : nullptr, reset)) return Source::Ended;
    if (source != Source::Ready) return source;
    g_backend->set_inputs(resolved);
    return reset ? Source::Recreate : Source::Ready;
}
uint32_t g_epoch = 0;  // RecordHook frames that did preview work (g_preview_mu)
thread_local uintptr_t t_record_app = 0;

// The client C behind the application, only while C's stock preview lives (its shared services exist).
struct ClientView {
    uintptr_t client = 0, client_diag = 0, stock_preview = 0;
    bool ready = false;
    int64_t now = 0, previous = 0;
};
ClientView read_client(uintptr_t app) {
    const auto& s = g_sites;
    ClientView v;
    uintptr_t host = 0, client = 0, stock = 0, ready = 0, started = 0;
    if (!seh_ptr(app + s.app_client_host, &host) || !host || !seh_ptr(host + s.client_host_client, &client) || !client)
        return v;
    v.client_diag = client;
    if (!seh_ptr(client + s.client_preview, &stock) || !stock) return v;
    v.stock_preview = stock;
    v.client = client;
    v.ready = seh_ptr(client + s.client_ready, &ready) && ready && seh_ptr(client + s.client_started, &started) && started &&
              seh_copy(&v.now, client + s.client_time, 8) && seh_copy(&v.previous, client + s.client_time_prev, 8);
    return v;
}
bool read_camera(kpreview::Camera* out, uintptr_t* ui_ctx_out = nullptr, uintptr_t* ui_slot_out = nullptr) {
    const auto& s = g_sites;
    uintptr_t ui = 0, slot = 0, bundle = 0;
    float raw[7] = {};
    const bool got_ui = s.ui_context && seh_ptr(s.ui_context, &ui) && ui;
    if (ui_ctx_out) *ui_ctx_out = ui;
    if (got_ui) {
        if (ui_slot_out) {
            seh_ptr(ui + s.ui_resource_slot, &slot);
            *ui_slot_out = slot ? slot : g_ui_slot.load(std::memory_order_acquire);
        }
        if (!seh_ptr(ui + s.ui_bundle, &bundle) || !bundle) return false;
    } else {
        slot = g_ui_slot.load(std::memory_order_acquire);
        if (ui_slot_out) *ui_slot_out = slot;
        if (!slot || !seh_ptr(slot + s.slot_bundle, &bundle) || !bundle) return false;
    }
    if (!seh_copy(raw, bundle + s.bundle_full, sizeof raw)) return false;
    for (const float f : raw) if (!std::isfinite(f)) return false;
    *out = kpreview::camera_from_view(raw, s.degrees_to_radians);
    return true;
}
bool read_scene_refs(kpreview::SceneRefs* out, uintptr_t* ui_ctx_out = nullptr, uintptr_t* ui_slot_out = nullptr) {
    const auto& s = g_sites;
    uintptr_t ui = 0, slot = 0, owner = 0, directory = 0;
    if (s.ui_context && seh_ptr(s.ui_context, &ui) && ui) {
        if (ui_ctx_out) *ui_ctx_out = ui;
        if (!seh_ptr(ui + s.ui_resource_slot, &slot) || !slot) return false;
    } else {
        slot = g_ui_slot.load(std::memory_order_acquire);
        if (!slot) return false;
    }
    if (ui_slot_out && !*ui_slot_out) *ui_slot_out = slot;
    if (!seh_ptr(slot, &owner) || !owner || !seh_ptr(owner + s.resources_directory, &directory) || !directory)
        return false;
    if (!seh_copy(out->scene.data(), directory + s.resources_scene, 16) || !seh_copy(out->post.data(), directory + s.resources_post, 16))
        return false;
    return kpreview::initialized(out->scene) && kpreview::initialized(out->post);  // copied from loaded resources only
}

void preview_check_fault() {
    char why[128];
    if (!g_backend || !g_backend->take_fault(why)) return;
    g_previews.disable(why);
    g_cap_dirty.store(true, std::memory_order_release);
    if (g_preview_api && g_preview_api->log) g_preview_api->log(g_preview_owner, KILN_LOG_ERROR, KilnStr{why, std::strlen(why)});
}

// Step 3, each recording stage (g_preview_mu): the overlay's drawing went off for the session -> every handle FAILS with
// why; it dropped its textures (the swapchain was recreated, its device went) -> READY handles wait for their next
// frame, whose publication registers the target's image again.
uint32_t preview_overlay_locked() {
    char why[160] = "";
    const uint32_t state = kui::vk::overlay_vk_state(&why);
    if (state == 2 && !g_previews.disabled()) {
        char text[128];
        std::snprintf(text, sizeof text, "Kiln's overlay does not draw in this session: %.80s", why);
        g_previews.disable(text);
        g_cap_dirty.store(true, std::memory_order_release);
    }
    const uint64_t gen = kui::vk::external_generation();
    if (gen != g_ext_gen) {
        g_ext_gen = gen;
        g_previews.wait_all(kpreview::kRedrawn);
    }
    return state;
}

// The capability row from what is known now; never under g_preview_mu.
void report_capability_now() {
    std::lock_guard cap(g_cap_mu);
    if (!g_caps || !g_caps->report) return;
    kpreview::CapabilityInput in;
    bool subjects = false;
    uint32_t subject_reason = KILN_CAP_REASON_SYMBOL_MISSING;
    char subject_why[160] = "";
    char fault[128] = "";
    {
        std::lock_guard lock(g_preview_mu);
        in.client = g_cap_client;
        in.build_problem = *g_cap_build_why ? g_cap_build_why : nullptr;
        in.sites = g_cap_sites;
        in.sites_why = g_cap_sites_why;
        in.installed = g_cap_installed;
        const bool world_ecs = subject::world && (subject::world->capabilities() & KILN_WORLD_CAP_ECS_READ);
        const bool lost = subject::observer_lost.load(std::memory_order_acquire);
        subjects = g_subjects_installed && world_ecs && !lost;
        if (!subjects) {
            if (lost) {
                subject_reason = KILN_CAP_REASON_FAULTED;
                std::snprintf(subject_why, sizeof subject_why, "an equipped character preview observer stopped");
            } else if (!g_subjects_installed && *g_cap_subject_why) {
                subject_reason = g_cap_subject_reason;
                std::snprintf(subject_why, sizeof subject_why, "%s", g_cap_subject_why);
            } else if (!world_ecs) {
                subject_reason = KILN_CAP_REASON_SERVICE_MISSING;
                std::snprintf(subject_why, sizeof subject_why, "client entity reads (world.ecs_read) are unavailable");
            } else {
                subject_reason = KILN_CAP_REASON_SYMBOL_MISSING;
                std::snprintf(subject_why, sizeof subject_why, "the equipped character resolver or client entity service is unavailable");
            }
        }
        if (g_previews.disabled_why(fault)) in.fault = fault;
    }
    char overlay_why[160] = "";
    in.overlay = kui::vk::overlay_vk_state(&overlay_why);
    in.overlay_why = overlay_why;
    const kpreview::CapabilityRow row = kpreview::capability_row(in);
    kpreview::CapabilityRow entity_row = row;
    if (in.installed && !in.fault && in.overlay != 2 && !subjects) {
        entity_row.state = KILN_CAP_UNAVAILABLE;
        entity_row.reason = subject_reason;
        std::snprintf(entity_row.text, sizeof entity_row.text, "%s", subject_why);
    }
    constexpr char entity[] = "ui.character_preview.entity";
    g_caps->report(g_preview_owner, KilnStr{entity, sizeof entity - 1}, entity_row.state, entity_row.reason,
                   KilnStr{entity_row.text, std::strlen(entity_row.text)});
    constexpr char name[] = "ui.character_preview";
    g_caps->report(g_preview_owner, KilnStr{name, sizeof name - 1}, row.state, row.reason, KilnStr{row.text, std::strlen(row.text)});
}
void report_capability_if_dirty() {
    if (g_cap_dirty.exchange(false, std::memory_order_acq_rel)) report_capability_now();
}
// vk.cpp, outside its locks, after the overlay's Vulkan state or its textures changed: the handles follow at once (the
// recording hook does the same each frame), then the capability.
void on_overlay_changed() {
    {
        std::lock_guard lock(g_preview_mu);
        if (g_backend) {
            preview_overlay_locked();
            update_preview_demand();
        }
    }
    g_cap_dirty.store(false, std::memory_order_relaxed);
    report_capability_now();
}

// RecordHook with work, a checked application and a live frame context: one recording stage.
struct DiagSnap {
    uint64_t record_entry_hits = 0;
    uint64_t record_hook_hits = 0;
    bool r14_ok = false;
    bool ctx_ok = false;
    uintptr_t client_ptr = 0;
    bool client_ready = false;
    uintptr_t stock_preview = 0;
    uint64_t predicate_hits = 0;
    bool fresh = false;
    bool has_local = false;
    bool has_subjects = false;
    bool on_world_thread = false;
    bool snapshot_ok = false;
    bool camera_ok = false;
    bool scene_refs_ok = false;
    uint32_t overlay_state = 0;
    const char* backend_stage = "none";
    uintptr_t ui_ctx = 0;
    uintptr_t ui_slot = 0;
    uint64_t scene_size = 0;
    uint32_t scene_resource = 0;
    uint8_t recorder = kRecorderNone;
    uint32_t format = 0;
};
struct DiagState {
    uint64_t wait_frames = 0;
    bool has_wait_start = false;
    std::chrono::steady_clock::time_point wait_started{};
    bool any_wait_logged = false;
    bool ready_logged = false;
    bool was_waiting = false;
    std::string last_gate;
    DiagSnap last_snap{};
};
DiagState g_diag;  // protected by g_preview_mu

struct DiagLogOut {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    int32_t level = 0;
    char text[640] = {};
};

const char* diag_blocking_gate(const DiagSnap& d) {
    if (!g_backend || g_previews.disabled() || g_backend->disabled()) return "backend_disabled";
    if (d.overlay_state == 2) return "overlay_off";
    if (d.record_entry_hits == 0) return "no_record_entry";
    if (d.record_hook_hits == 0) return "no_record_hook";
    if (!d.r14_ok) return "r14_mismatch";
    if (!d.ctx_ok) return "no_record_context";
    if (!d.client_ptr) return "no_client";
    if (!d.stock_preview) return "no_stock_preview";
    if (!d.client_ready) return "client_not_ready";
    if (d.has_local) {
        if (!d.predicate_hits) return "no_predicate_hits";
        if (!d.fresh) return "not_fresh";
        if (!d.on_world_thread) return "wrong_thread";
        if (!d.snapshot_ok) return "snapshot_failed";
    }
    if (!d.camera_ok) return "camera_failed";
    if (!d.scene_refs_ok) return "scene_refs_failed";
    if (d.backend_stage && std::strcmp(d.backend_stage, "ready") != 0 &&
        !(d.has_subjects && std::strcmp(d.backend_stage, "idle") == 0))
        return d.backend_stage;
    if (d.overlay_state != 1) return "overlay_pending";
    if (d.has_subjects && !d.has_local) return "waiting_subject_inputs";
    return "none";
}

void diag_format(DiagLogOut* out, int32_t level, const char* event, const char* gate, uint64_t frames, uint32_t waiting,
                 uint32_t ready, const DiagSnap& d) {
    out->api = g_preview_api;
    out->owner = g_preview_owner;
    out->level = level;
    std::snprintf(out->text, sizeof out->text,
                  "kiln.preview: %s gate=%s frames=%llu waiting=%u ready=%u "
                  "record_entry_hits=%llu record_hook_hits=%llu r14_ok=%d ctx_ok=%d "
                  "client_ptr=0x%llx client_ready=%d stock_preview=0x%llx predicate_hits=%llu fresh=%d "
                  "on_world_thread=%d snapshot_ok=%d camera_ok=%d scene_refs_ok=%d overlay_state=%u "
                  "backend_stage=%s ui_ctx=0x%llx ui_slot=0x%llx scene=%ux%u scene_resource=0x%x recorder=%s format=%u",
                  event, gate, static_cast<unsigned long long>(frames), waiting, ready,
                  static_cast<unsigned long long>(d.record_entry_hits),
                  static_cast<unsigned long long>(d.record_hook_hits), d.r14_ok ? 1 : 0, d.ctx_ok ? 1 : 0,
                  static_cast<unsigned long long>(d.client_ptr), d.client_ready ? 1 : 0,
                  static_cast<unsigned long long>(d.stock_preview), static_cast<unsigned long long>(d.predicate_hits),
                  d.fresh ? 1 : 0, d.on_world_thread ? 1 : 0, d.snapshot_ok ? 1 : 0, d.camera_ok ? 1 : 0,
                  d.scene_refs_ok ? 1 : 0, d.overlay_state, d.backend_stage ? d.backend_stage : "none",
                  static_cast<unsigned long long>(d.ui_ctx), static_cast<unsigned long long>(d.ui_slot),
                  static_cast<uint32_t>(d.scene_size), static_cast<uint32_t>(d.scene_size >> 32), d.scene_resource,
                  d.recorder == kRecorderNone ? "none" : d.recorder == kRecorderNotReached ? "not_reached"
                  : d.recorder == 1 ? "ready" : d.recorder == kRecorderDrawn ? "drawn" : "nothing_drawn",
                  d.format);
}

void diag_flush(const DiagLogOut& msg) {
    if (msg.level && msg.api && msg.api->log)
        msg.api->log(msg.owner, msg.level, KilnStr{msg.text, std::strlen(msg.text)});
}

// g_preview_mu held.
void diag_reset_episode_locked() {
    g_diag = {};
    g_diag_entry_hits.store(0, std::memory_order_relaxed);
    g_diag_hook_hits.store(0, std::memory_order_relaxed);
    g_diag_r14_ok.store(false, std::memory_order_relaxed);
    g_diag_ctx_ok.store(false, std::memory_order_relaxed);
    g_diag_scene_size.store(0, std::memory_order_relaxed);
    g_diag_scene_resource.store(0, std::memory_order_relaxed);
    g_diag_recorder.store(kRecorderNone, std::memory_order_relaxed);
    g_diag_format.store(0, std::memory_order_relaxed);
}
void diag_reset_if_idle_locked() {
    uint32_t waiting = 0, ready = 0;
    g_previews.counts(&waiting, &ready);
    if (waiting == 0 && ready == 0) diag_reset_episode_locked();
}

void diag_update_locked(bool count_frame, const DiagSnap* snap, DiagLogOut* out) {
    uint32_t waiting = 0, ready = 0;
    g_previews.counts(&waiting, &ready);
    if (waiting == 0 && ready == 0) {
        diag_reset_episode_locked();
        return;
    }
    if (snap) g_diag.last_snap = *snap;
    DiagSnap& d = g_diag.last_snap;
    d.record_entry_hits = g_diag_entry_hits.load(std::memory_order_relaxed);
    d.record_hook_hits = g_diag_hook_hits.load(std::memory_order_relaxed);
    d.predicate_hits = g_preview_refreshes.load(std::memory_order_relaxed);
    d.fresh = d.predicate_hits > g_preview_refresh_floor;
    d.r14_ok = g_diag_r14_ok.load(std::memory_order_relaxed);
    d.ctx_ok = g_diag_ctx_ok.load(std::memory_order_relaxed);
    d.scene_size = g_diag_scene_size.load(std::memory_order_relaxed);
    d.scene_resource = g_diag_scene_resource.load(std::memory_order_relaxed);
    d.recorder = g_diag_recorder.load(std::memory_order_relaxed);
    d.format = g_diag_format.load(std::memory_order_relaxed);
    if (!snap) {
        char why[160] = "";
        d.overlay_state = kui::vk::overlay_vk_state(&why);
        d.ui_slot = g_ui_slot.load(std::memory_order_acquire);
        uintptr_t ui = 0;
        if (g_sites.ui_context && seh_ptr(g_sites.ui_context, &ui)) d.ui_ctx = ui;
        d.backend_stage = g_backend ? (g_backend->disabled() ? "disabled" : g_backend->last_stage()) : "none";
    }
    const auto now = std::chrono::steady_clock::now();
    if (waiting > 0) {
        g_diag.was_waiting = true;
        g_diag.ready_logged = false;
        if (!g_diag.has_wait_start) {
            g_diag.has_wait_start = true;
            g_diag.wait_started = now;
        }
    }
    if (ready > 0 && waiting == 0 && !g_diag.ready_logged && g_diag.was_waiting) {
        const uint64_t waited_frames = g_diag.wait_frames;
        g_diag.ready_logged = true;
        g_diag.any_wait_logged = false;
        g_diag.has_wait_start = false;
        g_diag.wait_frames = 0;
        g_diag.last_gate.clear();
        diag_format(out, KILN_LOG_INFO, "ready", "none", waited_frames, waiting, ready, d);
        return;
    }
    if (waiting == 0) return;
    if (count_frame) ++g_diag.wait_frames;
    const bool elapsed_1s = (now - g_diag.wait_started) >= std::chrono::seconds(1);
    if (g_diag.wait_frames < 60 && !elapsed_1s) return;
    const char* gate = diag_blocking_gate(d);
    if (!g_diag.any_wait_logged || g_diag.last_gate != gate) {
        const char* ev = g_diag.any_wait_logged ? "waiting_gate_changed" : "waiting";
        g_diag.any_wait_logged = true;
        g_diag.last_gate = gate;
        diag_format(out, KILN_LOG_WARN, ev, gate, g_diag.wait_frames, waiting, ready, d);
    }
}

void diag_early_hook(bool r14_ok, bool ctx_ok, const char* stage) {
    DiagLogOut out;
    {
        std::lock_guard lock(g_preview_mu);
        if (!g_previews.demand()) return;
        DiagSnap d = g_diag.last_snap;
        d.r14_ok = r14_ok;
        d.ctx_ok = ctx_ok;
        d.backend_stage = stage;
        d.ui_slot = g_ui_slot.load(std::memory_order_acquire);
        uintptr_t ui = 0;
        if (g_sites.ui_context && seh_ptr(g_sites.ui_context, &ui)) d.ui_ctx = ui;
        char why[160] = "";
        d.overlay_state = kui::vk::overlay_vk_state(&why);
        diag_update_locked(true, &d, &out);
    }
    diag_flush(out);
}

void preview_frame(uintptr_t app, uintptr_t context, DiagLogOut* diag_out = nullptr) {
    std::lock_guard lock(g_preview_mu);
    if (!g_backend) return;
    preview_sync();
    uint32_t pre_wait = 0;
    g_previews.counts(&pre_wait, nullptr);
    if (pre_wait > 0) g_diag.was_waiting = true;
    kpreview::FrameState f;
    f.app = app;
    f.context = context;
    if (++g_epoch == 0) g_epoch = 1;
    f.clock.epoch = g_epoch;
    f.clock.presents = static_cast<uint32_t>(kui::vk_presents());
    const ClientView c = read_client(app);
    f.client = c.client;
    f.ready = c.ready;
    f.max_engine_instances = g_scene_pool_slots.load(std::memory_order_acquire);
    f.now = c.now;
    f.previous = c.previous;
    const uint64_t refreshes = g_preview_refreshes.load(std::memory_order_acquire);
    const bool fresh = refreshes > g_preview_refresh_floor;
    const uint32_t overlay_state = preview_overlay_locked();
    {
        std::lock_guard lk(g_draw_mu);
        g_draw_thread = std::this_thread::get_id();
    }
    const auto* api = g_preview_api;
    const bool on_world = api && api->size >= offsetof(KilnApi, on_world_thread) + sizeof(api->on_world_thread) &&
                          api->on_world_thread && api->on_world_thread(KILN_WORLD_CLIENT);
    const uint32_t live_demand = g_previews.demand();
    const size_t subject_count = g_subjects.count();
    const bool has_subjects = subject_count != 0;
    const bool has_local = live_demand > subject_count;
    bool snapshot_ok = false, camera_ok = false, scene_refs_ok = false;
    uintptr_t ui_ctx = 0, ui_slot = g_ui_slot.load(std::memory_order_acquire);
    if (live_demand && f.ready && !g_backend->disabled() && !g_previews.disabled()) {
        if (has_local && fresh) snapshot_ok = snapshot_locked(&f.in);
        if (has_subjects || snapshot_ok) {
            camera_ok = read_camera(&f.camera, &ui_ctx, &ui_slot);
            scene_refs_ok = read_scene_refs(&f.refs, &ui_ctx, &ui_slot);
        }
        f.inputs = camera_ok && scene_refs_ok && (has_subjects || (fresh && snapshot_ok));
    }
    if (!ui_ctx && g_sites.ui_context) seh_ptr(g_sites.ui_context, &ui_ctx);
    g_backend->begin_frame(f);
    g_previews.drain();
    if (live_demand && !g_backend->disabled() && !g_previews.disabled()) {
        SelectContext sel{&f.in, fresh && snapshot_ok, f.inputs};
        g_previews.produce_all(f.clock.epoch, &select_preview_inputs, &sel);
    }
    g_backend->end_frame();
    preview_check_fault();
    update_preview_demand();
    if (diag_out) {
        DiagSnap d;
        d.r14_ok = g_diag_r14_ok.load(std::memory_order_relaxed);
        d.ctx_ok = g_diag_ctx_ok.load(std::memory_order_relaxed);
        d.client_ptr = c.client_diag;
        d.client_ready = c.ready;
        d.stock_preview = c.stock_preview;
        d.predicate_hits = refreshes;
        d.fresh = fresh;
        d.has_local = has_local;
        d.has_subjects = has_subjects;
        d.on_world_thread = on_world;
        d.snapshot_ok = snapshot_ok;
        d.camera_ok = camera_ok;
        d.scene_refs_ok = scene_refs_ok;
        d.overlay_state = overlay_state;
        d.backend_stage = g_backend->disabled() ? "disabled" : (!f.inputs ? "skipped_no_inputs" : g_backend->last_stage());
        d.ui_ctx = ui_ctx;
        d.ui_slot = ui_slot;
        diag_update_locked(true, &d, diag_out);
    }
}

void on_record_entry(const kiln::gate::functions::ui::recordFrame::tap_entry::Event& ev) {
    const uintptr_t app = reinterpret_cast<uintptr_t>(ev.application);
    kui::gpu_frames::note_application(app);  // kiln.render's GPU frame clock reaches the graphics device from it
    const bool live = g_preview_live.load(std::memory_order_relaxed) != 0;
    if (live) g_diag_entry_hits.fetch_add(1, std::memory_order_relaxed);
    // the preview's work, Kiln's native images' pump (native_images.cpp), the character overlay's (overlay_store.cpp),
    // the kept world pictures' (scene_picture.cpp) or a frame somebody measures (work_time.cpp)
    const bool work = g_preview_work.load(std::memory_order_relaxed) || live || kui::native_images::busy() ||
                      kui::overlay_store::busy() || kui::scene_pictures::busy() || kui::work_time::wanted();
    t_record_app = work ? app : 0;
}
void on_record_hook(const kiln::gate::functions::ui::recordFrame::tap_recordHook::Event& ev) {
    const uintptr_t app = t_record_app;
    t_record_app = 0;
    if (!app) {
        if (g_preview_live.load(std::memory_order_acquire)) diag_early_hook(false, false, "no_record_entry");
        return;
    }
    g_diag_hook_hits.fetch_add(1, std::memory_order_relaxed);
    const uintptr_t options_slot = reinterpret_cast<uintptr_t>(ev.optionsSlot);
    const bool r14_ok = options_slot == app + g_sites.app_options;
    g_diag_r14_ok.store(r14_ok, std::memory_order_relaxed);
    if (!r14_ok) {  // not this call's application (static: R14 = app+0x34428)
        if (g_preview_live.load(std::memory_order_acquire)) diag_early_hook(false, false, "r14_mismatch");
        return;
    }
    kui::work_time::frame();          // first: it opens the frame the others count into; nothing while nobody asks
    kui::native_images::frame(app);  // its own lock and guards; nothing when it has no pools or images
    kui::overlay_store::frame(app);  // the same: nothing without overlay images or marked characters
    kui::scene_pictures::frame(app);  // the same: nothing without a mesh that shows a picture of the world
    if (!g_preview_work.load(std::memory_order_acquire)) return;
    uintptr_t context = 0;
    const uintptr_t frame_base = reinterpret_cast<uintptr_t>(ev.frameBase);
    const bool ctx_ok = seh_ptr(frame_base + static_cast<intptr_t>(g_sites.context), &context) && context;
    g_diag_ctx_ok.store(ctx_ok, std::memory_order_relaxed);
    if (!ctx_ok) {
        if (g_preview_live.load(std::memory_order_acquire)) diag_early_hook(true, false, "no_record_context");
        return;
    }
    DiagLogOut diag_out;
    preview_frame(app, context, &diag_out);
    diag_flush(diag_out);
    report_capability_if_dirty();
}
void on_ui_slot(const kiln::gate::functions::ui::gameUiFrame::tap_slotLoaded::Event& ev) {
    const uintptr_t slot = reinterpret_cast<uintptr_t>(ev.uiSlot);
    if (g_ui_slot.load(std::memory_order_relaxed) != slot)
        g_ui_slot.store(slot, std::memory_order_release);
}
void on_renderer_init(const kiln::gate::functions::preview::rendererInit::tap_entry::Event& ev) {
    const uintptr_t config = reinterpret_cast<uintptr_t>(ev.config);
    if (!config) return;
    uint32_t before = 0;
    kpreview::ScenePoolBudget budget{};
    if (!seh_promote_scene_pool(config, g_sites.renderer_max_scenes, g_sites.renderer_max_views, &before, &budget)) {
        g_scene_pool_slots.store(0, std::memory_order_release);
        if (g_preview_api && g_preview_api->log) {
            constexpr char msg[] =
                "kiln.preview: reading renderer init scene config faulted; character preview instances disabled";
            g_preview_api->log(g_preview_owner, KILN_LOG_WARN, KilnStr{msg, sizeof msg - 1});
        }
        return;
    }
    g_scene_pool_slots.store(budget.extra_slots, std::memory_order_release);
    kui::wview::renderer_starts(config, g_sites.renderer_max_scenes, g_sites.renderer_max_views, budget.target, budget.extra_slots);
    if (g_preview_api && g_preview_api->log) {
        char msg[192];
        if (budget.changed) {
            std::snprintf(msg, sizeof msg,
                          "kiln.preview: raised renderer renderScenePool maxScenes from %u to %u (%u preview slots available)",
                          before, budget.target, budget.extra_slots);
            g_preview_api->log(g_preview_owner, KILN_LOG_INFO, KilnStr{msg, std::strlen(msg)});
        } else if (budget.extra_slots) {
            std::snprintf(msg, sizeof msg,
                          "kiln.preview: renderer renderScenePool maxScenes already %u (%u preview slots available)",
                          before, budget.extra_slots);
            g_preview_api->log(g_preview_owner, KILN_LOG_INFO, KilnStr{msg, std::strlen(msg)});
        } else {
            std::snprintf(msg, sizeof msg,
                          "kiln.preview: could not raise renderer renderScenePool maxScenes (cur=%u); character preview instances disabled",
                          before);
            g_preview_api->log(g_preview_owner, KILN_LOG_WARN, KilnStr{msg, std::strlen(msg)});
        }
    }
}
void on_teardown(const kiln::gate::functions::preview::clientTeardown::tap_teardownHook::Event& ev) {
    if (!g_preview_work.load(std::memory_order_acquire)) return;
    {
        std::lock_guard lock(g_preview_mu);
        if (!g_backend || (!g_backend->live_engine_previews() && !g_previews.demand())) return;
        g_previews.end_all(KILN_PREVIEW_ENDED, KILN_PREVIEW_BINDING_CHANGED, "the client session ended");
        if (g_backend->live_engine_previews()) g_backend->teardown(reinterpret_cast<uintptr_t>(ev.appState));
        preview_check_fault();
        update_preview_demand();
        diag_reset_if_idle_locked();
    }
    report_capability_if_dirty();
}

bool preview_backend_resolve(const KilnApi* api, const KilnGateFunctionsApi* gf_api, kpreview::DescriptionConstants* k) {
    namespace gf = kiln::gate::functions;
    auto& s = g_sites;
    const auto sym = [&](const char* n, uintptr_t* out) { return preview_symbol(api, n, out); };
    const auto cst = [&](const char* n, uint32_t* out) { return preview_constant(api, n, out); };
    const auto fn_ready = [&](bool ok, const char* symbol) { return ok || site_missing(symbol); };
    const auto tap_ready = [&](uint32_t func_id, uint32_t tap_index, const char* symbol) {
        if (!gf_api || !gf_api->tap_info) return site_missing(symbol);
        KilnGameFuncTapInfo ti{};
        ti.size = sizeof ti;
        if (gf_api->tap_info(func_id, tap_index, &ti) != KILN_OK ||
            (ti.state != KILN_GF_STATE_RESOLVED && ti.state != KILN_GF_STATE_HOOKED))
            return site_missing(symbol);
        return true;
    };
    if (!fn_ready(gf::preview::factory::is_resolved(gf_api), gf::preview::factory::kSymbol) ||
        !fn_ready(gf::preview::destroy::is_resolved(gf_api), gf::preview::destroy::kSymbol) ||
        !fn_ready(gf::preview::update::is_resolved(gf_api), gf::preview::update::kSymbol) ||
        !fn_ready(gf::preview::render::is_resolved(gf_api), gf::preview::render::kSymbol) ||
        !fn_ready(gf::preview::imageAllocate::is_resolved(gf_api), gf::preview::imageAllocate::kSymbol) ||
        !fn_ready(gf::preview::imageRelease::is_resolved(gf_api), gf::preview::imageRelease::kSymbol) ||
        !fn_ready(gf::preview::renderGraphOwner::is_resolved(gf_api), gf::preview::renderGraphOwner::kSymbol) ||
        !fn_ready(gf::preview::imageFormat::is_resolved(gf_api), gf::preview::imageFormat::kSymbol) ||
        !fn_ready(gf::preview::imagePending::is_resolved(gf_api), gf::preview::imagePending::kSymbol) ||
        !fn_ready(gf::preview::imageSize::is_resolved(gf_api), gf::preview::imageSize::kSymbol) ||
        !fn_ready(gf::preview::imageFormatOf::is_resolved(gf_api), gf::preview::imageFormatOf::kSymbol) ||
        !sym("preview/FactorySize", &s.factory_size) || !sym("preview/UiContext", &s.ui_context) ||
        !tap_ready(gf::ui::gameUiFrame::kStableId, gf::ui::gameUiFrame::tap_slotLoaded::kTapIndex,
                   gf::ui::gameUiFrame::tap_slotLoaded::kSymbol) ||
        !tap_ready(gf::ui::recordFrame::kStableId, gf::ui::recordFrame::tap_entry::kTapIndex,
                   gf::ui::recordFrame::tap_entry::kSymbol) ||
        !tap_ready(gf::ui::recordFrame::kStableId, gf::ui::recordFrame::tap_recordHook::kTapIndex,
                   gf::ui::recordFrame::tap_recordHook::kSymbol) ||
        !tap_ready(gf::preview::clientTeardown::kStableId, gf::preview::clientTeardown::tap_teardownHook::kTapIndex,
                   gf::preview::clientTeardown::tap_teardownHook::kSymbol) ||
        !tap_ready(gf::preview::rendererInit::kStableId, gf::preview::rendererInit::tap_entry::kTapIndex,
                   gf::preview::rendererInit::tap_entry::kSymbol))
        return false;
    uint32_t disp8 = 0, valid = 0, snapshot = 0, payload = 0;
    if (!cst("preview/frame.context.disp8", &disp8) || disp8 > 0xff || !cst("preview/app.options", &s.app_options) ||
        !cst("preview/app.client_host", &s.app_client_host) || !cst("preview/client_host.client", &s.client_host_client) ||
        !cst("preview/client.ready", &s.client_ready) || !cst("preview/client.started", &s.client_started) ||
        !cst("preview/client.preview", &s.client_preview) || !cst("preview/client.time", &s.client_time) ||
        !cst("preview/client.time_prev", &s.client_time_prev) || !cst("preview/client.resources", &s.client_resources) ||
        !cst("preview/client.renderer", &s.client_renderer) || !cst("preview/client.shared", &s.client_shared) ||
        !cst("preview/client.color_helper", &s.client_color_helper) || !cst("preview/app.target_renderer", &s.app_target_renderer) ||
        !cst("preview/ui.bundle", &s.ui_bundle) || !cst("preview/slot.bundle", &s.slot_bundle) || s.slot_bundle > 0xff ||
        !cst("preview/bundle.full", &s.bundle_full) || !cst("preview/ui.resource_slot", &s.ui_resource_slot) ||
        !cst("preview/resources.directory", &s.resources_directory) ||
        !cst("preview/resources.scene", &s.resources_scene) || !cst("preview/resources.post", &s.resources_post) ||
        !cst("preview/target.desc_flags", &s.target_flags) || !cst("preview/target.usage", &s.target_usage) || s.target_usage > 0xffff ||
        !cst("preview/instance.recorded", &s.instance_recorded) || s.instance_recorded != 0x508 ||
        !cst("preview/instance.scene", &s.instance_scene) || !cst("preview/instance.resource", &s.instance_resource) ||
        !cst("preview/scene.flags", &s.scene_flags) || !cst("preview/scene.size", &s.scene_size) ||
        !cst("preview/scene.auto_size", &s.scene_auto_size) || s.scene_auto_size != 0x100 ||
        !cst("preview/scene.view", &s.scene_view) || !cst("preview/view.picture", &s.view_picture) ||
        !cst("preview/renderer_config.max_scenes", &s.renderer_max_scenes) ||
        !cst("preview/renderer_config.max_views", &s.renderer_max_views) ||
        !cst("preview/options.valid", &valid) || !cst("preview/options.snapshot_bytes", &snapshot) ||
        !cst("preview/description.bytes", &payload)) return false;
    if (s.renderer_max_scenes > 0xff || s.renderer_max_views > 0xff || s.renderer_max_scenes == s.renderer_max_views)
        return site_missing("the renderer scene pool config layout");
    // Kiln's options record has the proven layout of this build, or the backend stays off.
    if (valid != kpreview::OptionsLayout::valid || payload != kpreview::OptionsLayout::valid || snapshot != kpreview::OptionsLayout::bytes)
        return site_missing("the options record layout");
    s.context = static_cast<int8_t>(static_cast<uint8_t>(disp8));  // mov rcx,[rbp+disp8]: signed (0xc8 = -0x38)
    if (s.context >= 0) return site_missing("preview/frame.context.disp8");
    // The build's constant data, checked against sigdb's statically proven values (.rdata is not scanned at runtime).
    char text[37] = {};
    uintptr_t at = 0;
    uint32_t word = 0, hash = 0;
    kpreview::Guid parsed{};
    if (!sym("preview/AnimationGuidText", &at) || !seh_copy(text, at, 36) || !kpreview::parse_engine_guid(text, 36, &k->animation))
        return site_missing("preview/AnimationGuidText");
    for (int n = 0; n != 4; ++n) {
        char name[40];
        std::snprintf(name, sizeof name, "preview/AnimationGuid.word%d", n);
        if (!cst(name, &word) || std::memcmp(k->animation.data() + 4 * n, &word, 4) != 0) return site_missing(name);
    }
    for (int g = 0; g != 2; ++g) {
        kpreview::Guid& out = g ? k->gender1 : k->gender0;
        char name[40];
        std::snprintf(name, sizeof name, "preview/Gender%dGuid", g);
        if (!sym(name, &at) || !seh_copy(out.data(), at, 16)) return site_missing(name);
        for (int n = 0; n != 4; ++n) {
            std::snprintf(name, sizeof name, "preview/Gender%dGuid.word%d", g, n);
            if (!cst(name, &word) || std::memcmp(out.data() + 4 * n, &word, 4) != 0) return site_missing(name);
        }
    }
    if (!sym("preview/HashGuidText", &at) || !seh_copy(text, at, 36) || !kpreview::parse_engine_guid(text, 36, &parsed) ||
        !cst("preview/description.guid_hash", &hash) || kpreview::engine_guid_hash(parsed) != hash) return site_missing("preview/HashGuidText");
    k->hash = hash;
    uintptr_t d2r_at = 0;
    if (!sym("preview/DegreesToRadians", &d2r_at) || !seh_copy(&s.degrees_to_radians, d2r_at, 4) ||
        s.degrees_to_radians != static_cast<float>(3.14159265358979323846 / 180.0)) return site_missing("preview/DegreesToRadians");
    // Step 3: an engine reference's texture and the Vulkan image behind it (the bridge's names).
    if (!sym("preview/VulkanBackendVtable", &s.vulkan_vtable) || !cst("preview/owner.device", &s.owner_device) ||
        !cst("preview/owner.textures", &s.owner_textures) || !cst("preview/device.backend", &s.device_backend) ||
        !cst("preview/backend.vulkan", &s.backend_vulkan) || !cst("preview/vulkan.device", &s.vulkan_device) ||
        !cst("preview/texture.width", &s.texture_width) || !cst("preview/texture.height", &s.texture_height) ||
        !cst("preview/texture.layers", &s.texture_layers) || !cst("preview/texture.type", &s.texture_type) ||
        !cst("preview/texture.format", &s.texture_format) || !cst("preview/texture.samples", &s.texture_samples) ||
        !cst("preview/texture.mips", &s.texture_mips) || !cst("preview/texture.usage", &s.texture_usage) ||
        !cst("preview/texture.image", &s.texture_image) || !cst("preview/vk_format.max", &s.format_max)) return false;
    // captured d8/d32 fields of small objects: anything else is not this layout
    for (const uint32_t o : {s.owner_device, s.texture_width, s.texture_height, s.texture_layers, s.texture_type, s.texture_format,
                             s.texture_samples, s.texture_mips, s.texture_usage, s.texture_image})
        if (o > 0xff) return site_missing("the Vulkan texture layout");
    if (s.owner_textures > 0x10000 || s.device_backend > 0x10000 || s.backend_vulkan + s.vulkan_device > 0x10000 ||
        !s.format_max || s.format_max > 0xff) return site_missing("the Vulkan texture layout");
    k->format_max = s.format_max;
    // The stock factory call's and target description's layouts (since 0.2.0-dev.32.16 captured, not compiled in): after
    // the names above, so a capture sigdb could not find keeps its own reason; here only fields that do not fit.
    kpreview::FactorySlots fs;
    kpreview::TargetSlots ts;
    if (!cst("preview/factory.config", &fs.config) || !cst("preview/factory.resources", &fs.resources) ||
        !cst("preview/factory.renderer", &fs.renderer) || !cst("preview/factory.shared", &fs.shared) ||
        !cst("preview/factory.color_helper", &fs.color_helper) || !cst("preview/factory.size", &fs.size) ||
        !cst("preview/factory.flag", &fs.flag) || !cst("preview/factory.result", &fs.result) ||
        !cst("preview/factory.status", &fs.status) || !cst("preview/factory.made", &fs.made) ||
        !cst("preview/target.desc", &ts.desc) || !cst("preview/target.width", &ts.width) ||
        !cst("preview/target.height", &ts.height) || !cst("preview/target.depth", &ts.depth) ||
        !cst("preview/target.flags_at", &ts.flags) || !cst("preview/target.kind", &ts.kind) ||
        !cst("preview/target.format", &ts.format) || !cst("preview/target.usage_at", &ts.usage) ||
        !cst("preview/target.zero_q0", &ts.zero_q0) || !cst("preview/target.zero_q1", &ts.zero_q1) ||
        !cst("preview/target.zero_d", &ts.zero_d) || !cst("preview/target.zero_b0", &ts.zero_b0) ||
        !cst("preview/target.zero_b1", &ts.zero_b1)) return false;
    if (!kpreview::resolve_factory_layout(fs, kConfigRoom, kResultRoom, &s.factory_layout))
        return site_missing("the stock factory call's config and result layout");
    size_t extent = 0;
    if (!kpreview::resolve_target_layout(ts, kTargetRoom, &s.target_layout, &extent))
        return site_missing("the stock target description's layout");
    return true;
}

// The backend goes in only when the inputs (2b) did and every 2c and step-3 (bridge) site resolved; its hooks go in together
// or not at all.
bool preview_backend_install(const KilnApi* api, const KilnGateFunctionsApi* gf_api, KilnOwner owner) {
    static kpreview::DescriptionConstants constants;
    if (!preview_backend_resolve(api, gf_api, &constants)) return g_cap_sites = false;
    const auto log_sub_error = [&](const char* site, KilnResult rc) {
        if (!api->log) return;
        char msg[160];
        std::snprintf(msg, sizeof msg, "preview: subscribing %s via kiln.gate.functions failed (%d)", site,
                      static_cast<int>(rc));
        api->log(owner, KILN_LOG_WARN, KilnStr{msg, std::strlen(msg)});
    };
    namespace gf = kiln::gate::functions;
    auto teardown = gf::preview::clientTeardown::tap_teardownHook::observe<&on_teardown>(gf_api, owner, 0, 0, "preview/TeardownHook");
    if (!teardown) {
        log_sub_error("preview.clientTeardown#teardownHook", teardown.status());
        return false;
    }
    // Subscribe record_hook before record_entry so an in-flight RecordFrame never sets t_record_app without clearing it.
    auto record_hook = gf::ui::recordFrame::tap_recordHook::observe<&on_record_hook>(gf_api, owner);
    if (!record_hook) {
        log_sub_error("ui.recordFrame#recordHook", record_hook.status());
        return false;
    }
    auto record_entry = gf::ui::recordFrame::tap_entry::observe<&on_record_entry>(gf_api, owner);
    if (!record_entry) {
        log_sub_error("ui.recordFrame#entry", record_entry.status());
        return false;
    }
    auto ui_slot = gf::ui::gameUiFrame::tap_slotLoaded::observe<&on_ui_slot>(gf_api, owner);
    if (!ui_slot) {
        log_sub_error("ui.gameUiFrame#slotLoaded", ui_slot.status());
        return false;
    }
    auto renderer_init = gf::preview::rendererInit::tap_entry::observe<&on_renderer_init>(gf_api, owner, 0, 0, "preview/RendererInit");
    if (!renderer_init) {
        log_sub_error("preview.rendererInit#entry", renderer_init.status());
        return false;
    }
    auto* backend = new kpreview::Backend(g_engine, g_bridge, constants);
    backend->share(kui::wview::scenes());
    if (!g_previews.attach(backend, true)) {  // advertised (step 3): kiln.ui's image draws sample its targets
        delete backend;  // never reachable: the hooks act only through g_backend
        return false;
    }
    auto& subs = preview_gf_subs();
    subs.teardown = std::move(teardown);
    subs.record_entry = std::move(record_entry);
    subs.record_hook = std::move(record_hook);
    subs.ui_slot = std::move(ui_slot);
    subs.renderer_init = std::move(renderer_init);
    subject::animation = constants.animation;
    g_backend = backend;
    g_cap_installed = true;
    return true;
}

KilnResult create_preview(KilnOwner owner, KilnEntity subject_id, uint32_t w, uint32_t h, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!kpreview::Core::valid_size(w, h)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_preview_mu);
    if (g_previews.is_revoked(owner)) return KILN_ERR_REVOKED;
    preview_sync();
    KilnObjectRef ref{};
    kpreview::TemplateIdentity tmpl{};
    kpreview::Subjects::Opening opening(g_subjects, subject_id);
    if (subject_id) {
        // kiln.client counts joins, kiln.world increments on start AND stop. Never use the former as an ECS epoch.
        if (!g_previews.bound() || !g_subjects_installed || !subject::world ||
            subject::observer_lost.load(std::memory_order_acquire) ||
            !(subject::world->capabilities() & KILN_WORLD_CAP_ECS_READ)) return KILN_ERR_UNAVAILABLE;
        const auto session = subject::world->game_world_session(KILN_WORLD_CLIENT);
        if (!session) return KILN_ERR_UNAVAILABLE;
        const auto rc = subject::world->entity_open(g_preview_owner, g_preview_owner, KILN_WORLD_CLIENT, session, subject_id, &ref);
        if (rc != KILN_OK) return rc;
        if (ref.entity != subject_id || ref.session != session || ref.world_kind != KILN_WORLD_CLIENT) return KILN_ERR_UNAVAILABLE;
        const auto eq = subject::check_equipped(ref);
        if (eq == subject::Equipped::Gone) return KILN_ERR_NOT_FOUND;
        if (eq != subject::Equipped::Yes) return KILN_ERR_UNAVAILABLE;
        KilnObjectInfo info{};
        info.size = sizeof info;
        if (subject::world->entity_validate(g_preview_owner, &ref, &info) != KILN_OK ||
            info.status != KILN_ECS_OK || !(info.flags & KILN_OBJECT_ALIVE) ||
            subject::read_template(ref, info, tmpl) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    }
    uint32_t pre_waiting = 0, pre_ready = 0;
    g_previews.counts(&pre_waiting, &pre_ready);
    if (pre_waiting == 0 && pre_ready == 0) diag_reset_episode_locked();
    const KilnHandle image = kui::image_create_preview(owner, w, h);
    if (!image) return KILN_ERR_INTERNAL;
    const auto rc = g_previews.create(owner, w, h, out, image);
    if (rc == KILN_OK && subject_id && g_previews.is_live(*out)) g_subjects.add(*out, ref, tmpl);
    update_preview_demand();
    if (rc == KILN_OK) {
        uint32_t waiting = 0;
        g_previews.counts(&waiting, nullptr);
        if (waiting > 0) {
            g_diag.was_waiting = true;
            g_diag.ready_logged = false;
            if (!g_diag.has_wait_start) {
                g_diag.has_wait_start = true;
                g_diag.wait_started = std::chrono::steady_clock::now();
            }
        }
    } else {
        kui::image_free(image);
    }
    return rc;
}
KilnResult KILN_CALL preview_create(KilnOwner owner, uint32_t w, uint32_t h, KilnHandle* out) {
    return create_preview(owner, 0, w, h, out);
}
KilnResult KILN_CALL preview_create_entity(KilnOwner owner, KilnEntity id, uint32_t w, uint32_t h, KilnHandle* out) {
    if (!id) {
        if (out) *out = 0;
        return KILN_ERR_INVALID_ARGUMENT;
    }
    return create_preview(owner, id, w, h, out);
}
KilnResult KILN_CALL preview_resize(KilnHandle handle, uint32_t w, uint32_t h) {
    std::lock_guard lock(g_preview_mu);
    if (g_previews.demand()) preview_sync();
    const auto rc = g_previews.resize(handle, w, h);
    KilnHandle image = 0;
    if (rc == KILN_OK && g_previews.image(handle, &image) == KILN_OK && image) kui::image_preview_resize(image, w, h);
    return rc;
}
KilnResult KILN_CALL preview_info(KilnHandle handle, KilnPreviewInfo* out) {
    DiagLogOut diag_out;
    KilnResult rc = KILN_ERR_INTERNAL;
    {
        std::lock_guard lock(g_preview_mu);
        if (g_previews.demand()) preview_sync();
        rc = g_previews.info(handle, out);
        if (rc == KILN_OK && g_previews.demand()) diag_update_locked(false, nullptr, &diag_out);
    }
    diag_flush(diag_out);
    return rc;
}
KilnResult KILN_CALL preview_release(KilnHandle handle) {
    std::lock_guard lock(g_preview_mu);  // the draw table drops it before this returns (update_preview_demand)
    KilnHandle image = 0;
    const auto rc = g_previews.release(handle, &image);
    update_preview_demand();
    diag_reset_if_idle_locked();
    if (image) kui::image_free(image);
    return rc;
}
KilnResult KILN_CALL preview_image(KilnHandle handle, KilnHandle* out) {
    std::lock_guard lock(g_preview_mu);
    if (g_previews.demand()) preview_sync();
    return g_previews.image(handle, out);
}
KilnResult KILN_CALL preview_status(KilnPreviewStatus* out) {
    std::lock_guard lock(g_preview_mu);
    if (g_previews.demand()) preview_sync();
    return g_previews.status(out);
}
KilnResult KILN_CALL preview_set_rotation(KilnHandle handle, float radians) {
    if (!std::isfinite(radians)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_preview_mu);
    if (g_previews.demand()) preview_sync();
    return g_previews.set_rotation(handle, radians);
}
void KILN_CALL preview_owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lock(g_preview_mu);
    for (const auto image : g_previews.revoke_owner(owner)) kui::image_free(image);
    update_preview_demand();
    diag_reset_if_idle_locked();
}
// g_preview_mu held. This watch is independent of CharacterBones.Drawn's time-limited one.
void stop_silhouette() {
    if (!g_pose_player) return;
    g_bones->silhouette(g_pose_player, nullptr, nullptr, nullptr, nullptr, 0);
    g_pose_player = 0;
    g_producer_demand.store(g_preview_local_live.load(), std::memory_order_release);
}

KilnResult KILN_CALL local_silhouette(KilnPreviewSilhouette* out) {
    std::lock_guard lock(g_preview_mu);
    if (!out) {
        stop_silhouette();
        return KILN_OK;
    }
    if (out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    out->player = out->model_count = out->joint_count = 0;
    const auto* api = g_preview_api;
    if (!g_preview_inputs_ready || !api || api->size < offsetof(KilnApi, on_world_thread) + sizeof(api->on_world_thread) ||
        !api->service || !api->on_world_thread ||
        !api->on_world_thread(KILN_WORLD_CLIENT) || !api->world || !api->singleton || !g_preview_client) return KILN_ERR_UNAVAILABLE;
    KilnClientState current{};
    current.size = sizeof current;
    const auto local = kui::invisible::hidden_local.load();
    if (!local || g_preview_client->state(&current) != KILN_OK || current.local_player != local ||
        (current.session != KILN_SESSION_HOST && current.session != KILN_SESSION_REMOTE)) {
        stop_silhouette();
        return KILN_ERR_NOT_FOUND;
    }
    out->player = local;
    if (local != g_pose_player) {
        stop_silhouette();
        const auto* bones = static_cast<const KilnBoneLayerApi*>(api->service({KILN_BONE_LAYER_SERVICE, sizeof(KILN_BONE_LAYER_SERVICE) - 1},
                                                                             KILN_BONE_LAYER_VERSION));
        if (!bones || bones->header.size < sizeof *bones || !bones->silhouette) return KILN_ERR_UNAVAILABLE;
        g_bones = bones;
        g_pose_player = local;
        g_pose_floor = g_preview_refreshes.load(std::memory_order_acquire);
        g_producer_demand.store(1, std::memory_order_release);
    }
    out->joint_count = g_bones->silhouette(local, out->position, out->rotation, out->scale, out->matrices, 256);
    kpreview::Inputs in;
    const auto& layout = subject::layout;
    const auto seq = g_preview_refreshes.load(std::memory_order_acquire);
    if (!layout.count || layout.count > 32 || layout.stride < 32 || uint64_t{layout.count} * layout.stride != in.prefix.size() ||
        !out->joint_count || seq == g_pose_floor || !guarded_preview_inputs(api, g_preview_inputs, seq, &in) ||
        !kpreview::prefix_has_model(in.prefix, layout.count, layout.stride, in.selection_mask)) return KILN_ERR_NOT_FOUND;
    for (uint32_t i = 0; i < layout.count; ++i) {
        if (in.selection_mask & (1u << i)) continue;
        const auto* guid = in.prefix.data() + i * layout.stride;
        for (unsigned n = 0; n < 2; ++n, guid += 16) {
            if (std::none_of(guid, guid + 16, [](uint8_t b) { return b != 0; })) break;
            std::memcpy(out->models[out->model_count++], guid, 16);
        }
    }
    return KILN_OK;
}

void KILN_CALL preview_world(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    std::lock_guard lock(g_preview_mu);
    stop_silhouette();
    if (g_previews.demand()) g_previews.bind(e->event == KILN_WORLD_STOPPING ? 0 : e->session, 0, e->session);
    update_preview_demand();
    diag_reset_if_idle_locked();
}
const KilnPreviewApi kPreviewTable = {{sizeof(KilnPreviewApi), KILN_PREVIEW_VERSION}, &preview_create, &preview_resize,
                                    &preview_info, &preview_release, &preview_image, &preview_status,
                                    &preview_set_rotation, &preview_create_entity, &local_silhouette};
}

namespace kui {
const KilnPreviewApi* preview_table() { return &kPreviewTable; }
bool preview_snapshot(kpreview::Inputs* out) {
    if (!out) return false;
    *out = {};
    if (!g_preview_local_live.load(std::memory_order_acquire)) return false;
    std::lock_guard lock(g_preview_mu);
    return snapshot_locked(out);
}
bool preview_published(KilnHandle handle, kpreview::PublishedTarget* out) {
    std::lock_guard lock(g_preview_mu);
    return g_previews.published(handle, out) == KILN_OK;
}
bool preview_texture(KilnHandle image, uint64_t* tex_id) {
    std::lock_guard lk(g_draw_mu);
    const auto it = g_draw.find(image);
    if (it == g_draw.end()) return false;
    if (std::this_thread::get_id() != g_draw_thread) {
        // the game presented on another thread than it recorded on: its submit may not precede this draw (r167c)
        if (!g_draw_thread_said.exchange(true) && g_preview_api && g_preview_api->log) {
            constexpr char text[] = "ui: a character preview is not drawn: the game presents on another thread than it records "
                                    "the preview on, so its frame may not be submitted before Kiln's overlay samples it";
            g_preview_api->log(g_preview_owner, KILN_LOG_WARN, KilnStr{text, sizeof text - 1});
        }
        return false;
    }
    return kui::vk::external_sample(it->second, tex_id);
}
bool preview_frame_link(char (&why)[160]) {
    std::lock_guard lock(g_preview_mu);
    why[0] = 0;
    if (g_cap_installed) return true;
    if (!g_cap_client) std::snprintf(why, sizeof why, "not a client");
    else if (*g_cap_build_why) std::snprintf(why, sizeof why, "%s", g_cap_build_why);
    else if (*g_cap_sites_why) std::snprintf(why, sizeof why, "%s", g_cap_sites_why);
    else if (!g_preview_inputs_ready) std::snprintf(why, sizeof why, "ui.character_preview_backend is off on this game build");
    else std::snprintf(why, sizeof why, "its links could not be installed (the log says which)");
    return false;
}
void preview_unload() {
    kiln::gate::functions::Subscription ui_slot, renderer_init, record_hook, record_entry, teardown, predicate, subject_sub, retire, insert;
    {
        std::lock_guard lock(g_preview_mu);
        auto& subs = preview_gf_subs();
        subject_sub = std::move(subs.subject);
        retire = std::move(subs.retire);
        insert = std::move(subs.insert);
        g_subjects_installed = false;
        subject::world = nullptr;
        g_previews.end_all(KILN_PREVIEW_ENDED, KILN_PREVIEW_BINDING_CHANGED, "the preview service unloaded");
        update_preview_demand();
        ui_slot = std::move(subs.ui_slot);
        renderer_init = std::move(subs.renderer_init);
        record_hook = std::move(subs.record_hook);
        record_entry = std::move(subs.record_entry);
        teardown = std::move(subs.teardown);
        predicate = std::move(subs.predicate);
    }
    ui_slot.reset();
    renderer_init.reset();
    record_entry.reset();
    record_hook.reset();
    teardown.reset();
    predicate.reset();
    subject_sub.reset();
    retire.reset();
    insert.reset();
}
void preview_ready(const KilnApi* api, KilnOwner owner) {
    if (!api || !api->service) return;
    const KilnGateFunctionsApi* gf_api = kiln::gate::functions::bind_from(api);
    const auto* client = static_cast<const KilnClientApi*>(api->service(KilnStr{KILN_CLIENT_SERVICE, sizeof(KILN_CLIENT_SERVICE) - 1}, 1));
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    bool backend = false;
    {
        std::lock_guard lock(g_preview_mu);
        g_preview_api = api;
        g_preview_owner = owner;
        g_ui_slot.store(0, std::memory_order_relaxed);
        if (!g_backend) g_scene_pool_slots.store(0, std::memory_order_relaxed);
        diag_reset_episode_locked();
        g_caps = caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) ? caps : nullptr;
        g_cap_client = !(api->size >= offsetof(KilnApi, side) + sizeof(api->side) && api->side) || api->side() == KILN_SIDE_CLIENT;
        g_cap_sites = false;
        g_cap_sites_why[0] = 0;
        KilnBuildInfo build;
        g_preview_inputs_ready = preview_client_build(api, &build) && preview_inputs_install(api, gf_api, owner, build);
        if (client && client->header.size >= offsetof(KilnClientApi, state) + sizeof(client->state) && client->state)
            g_preview_client = client;
        backend = g_preview_inputs_ready && (g_backend || preview_backend_install(api, gf_api, owner));
        g_subjects_installed = backend && subject::install(api, gf_api, owner);
        if (backend && !g_subjects_installed && g_cap_subject_reason == KILN_CAP_REASON_FAULTED && api->log) {
            const std::string line = std::string("ui: mods can't show a character with its equipment from the world until the game "
                                                 "starts again: ") + g_cap_subject_why + " (the hooks lines above say why)";
            api->log(owner, KILN_LOG_WARN, KilnStr{line.data(), line.size()});
        }
        update_preview_demand();
    }
    const auto* hooks = static_cast<const KilnHooksApi*>(api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    KilnHandle h = 0;
    if (hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(hooks->subscribe_owner_retiring) &&
        hooks->subscribe_owner_retiring)
        hooks->subscribe_owner_retiring(owner, &preview_owner_retiring, nullptr, &h);
    if (api->size >= offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world) && api->subscribe_world)
        api->subscribe_world(owner, &preview_world, nullptr, &h);
    (void)backend;
    // ui.character_preview: unavailable with the precise reason, pending until the overlay draws with Vulkan, then
    // available; again on every change of the overlay's state and after a fault (report_capability_now)
    kui::vk::set_overlay_listener(&on_overlay_changed);
    report_capability_now();
}
}

// The renderer's start is watched here already (on_renderer_init): a second view's reserve does not watch it a second time.
bool kui::wview::previews_watch_renderer() {
    std::lock_guard lock(g_preview_mu);
    return g_cap_installed;
}
