// SPDX-License-Identifier: MIT
// The VfxBlock builder: a definition (the "vfx" section of blocks/*.json, the same shape C# serialises) -> VfxResource,
// VfxMeshResource, RenderTextureResource and their blobs, using Kiln's starter modules. Nothing from the game goes into the output and
// no compiler is needed. Format: docs/kiln/services/vfx-cook.md. Recipe and evidence: docs/re/vfx.md sections 2, 3.6, 4.3, 6.
//
// Portable on purpose: no Windows, no game memory, no Kiln API. kiln-vfx.dll runs it at boot (boot.cpp) and tools/vfxcook/native builds
// the same code as kiln-vfxcook, so what the offline tests prove about the bytes holds for what the game is served.
#pragma once
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <vector>

#include "../data_store.h"
#include "../texture_pool.h"
#include "contenthash.h"
#include "subsurface.h"
#include "nlohmann/json.hpp"

namespace kvb {

using Bytes = std::vector<uint8_t>;
using ojson = nlohmann::ordered_json;

// ---- ids ---------------------------------------------------------------------------------------------------------------------
struct Guid {
    uint8_t b[16] = {};  // the game's byte order (.NET Guid.ToByteArray())
    auto operator<=>(const Guid&) const = default;
};
std::string guid_text(const Guid& g);
// The rule of Kiln.Blocks' BlockIds: UUIDv5 of "<mod>:<kind>:<name>", namespace 6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77.
Guid block_id(const std::string& mod, const std::string& kind, const std::string& name);

// keen:: type hashes (FNV-1a of the qualified name), what kiln.assets keys resources by.
constexpr uint32_t kTypeVfx = 0xe64ee036u;      // keen::VfxResource
constexpr uint32_t kTypeMesh = 0x8e2c1e03u;     // keen::VfxMeshResource
constexpr uint32_t kTypeTexture = 0x3002d39du;  // keen::RenderTextureResource
constexpr uint32_t kTypeGpc = 0x647628d6u;      // keen::GpcResource
constexpr uint32_t kTypeMaterial = 0xaee1894bu; // keen::RenderMaterialResource
constexpr uint32_t kTypeDecal = 0x519eff77u;    // keen::RenderDecal

// ---- limits ------------------------------------------------------------------------------------------------------------------
constexpr uint32_t kMaxEntries = 55;        // particle entries in one VFX: vanilla's largest. More warns, up to kEntrySlots
constexpr uint32_t kEntrySlots = 64;        // the game starts an effect with two fixed lists of 64 and ends the game past them (docs/re/vfx.md 12)
constexpr uint32_t kMaxAlive = 798914;      // one entry's maxCount: more never fits kParticleMemory (72 B of state and 12 B of lists each)
constexpr uint64_t kParticleMemory = 0x4000000;  // the particle memory every effect in the world shares, at most (docs/re/vfx.md 12)
// DecalSurfaces: the game's DecalMaterialData.decalLayerMask bits (Terrain 1, Buildings 2, Roofs 4, Props 8, Characters 16,
// BuildingDecorations 32, ScatterDecorations 64; 128 is VFX models, which no name here has).
constexpr uint32_t kDecalSurfacesAll = 127, kDecalSurfaceTerrain = 1, kDecalSurfaceCharacters = 16, kDecalSurfacesDefault = kDecalSurfacesAll & ~kDecalSurfaceCharacters;
constexpr float kDecalRoughness = 0.7f;     // what the game's lighting takes without a roughness map (metallic: 0)
constexpr float kDecalMaxSlope = 66.0f;     // normalFade 0.8, the game's own
constexpr uint32_t kMaxResourceData = 65532;// gpuResourceData: Range16 offsets, a multiple of 4 (hard format ceiling)
constexpr uint32_t kMaxTextureSide = 2048;  // lint KL322 warning threshold for particle textures (hard format ceiling is kMaxTextureFormatSide)
constexpr uint32_t kMinTextureSide = 4;     // a BC7 block
constexpr float kBurstDuration = 0.001f;    // a burst-only emitter's duration: above 0, or it waits for a stop (docs/re/vfx.md 3.6)
constexpr uint32_t kDefaultKillTime = 10;   // vanilla's value in 1,577 of 1,611 (client 27410447)

// The compact sprite module of the game's own VFX (docs/re/vfx.md 3.7). "gameSpriteModule" draws a block's particles with it, which tells a
// problem in the data path (resources, patches, meshes, textures) from a problem in Kiln's sprite module. Its blob is the game's, and a game
// update can recompile or remove it, so it goes by the content hashes seen so far, newest first: the block is refused unless the game has
// one of them. Both are 25,472 B and take the same 64-B state and 48-B block.
constexpr ContentHash kGameSpriteModules[] = {
    {25472, 3784673541u, 3277134358u, 3282807596u},  // client 27410447 (svn 1326332)
    {25472, 2458470088u, 2128813632u, 3226514388u},  // client 26430625 (svn 1287369)
};

// ---- budget (docs/re/vfx.md 4.3, 5.1; capacities are immediates in VfxSystemCreate 0x198590 and RenderInit 0x103678) --------------
// Overflow of VFX, meshes, mesh memory, sounds, curves, decals or streamed textures is fatal in the game ("too many vfx resources",
// "too many streamed textures", ...), so a mod that would overflow those gets nothing registered. Overflowing Pbr materials (4,096) or
// Grid transparent materials (128) is not fatal (docs/re/vfx.md 5.1: MaterialAcquire 0xcf540 / MaterialUpdate 0xd1490 put excess
// materials into state 4 so their models do not draw; nothing aborts), so those warn and admit the mod.
struct GameCounts {
    // vfx, meshes and mesh_bytes: client 27410447 (svn 1326332). The counts are the fallback for a game whose directory can't be read.
    uint32_t vfx = 1611, meshes = 655, curves = 8, sounds = 6;
    uint64_t mesh_bytes = 17789548;  // the sum of every VfxMeshResource blob, all loaded at init. Not in the directory's tables: measured per build
    // Client 27410447 / kfc 1326332 (tools/vfxcook/tests/test_material.py WithTheGame counts both; svn 1287369 had 3,403 and 13,930).
    uint32_t materials = 3471;            // RenderMaterialResources on the Pbr effect: the directory's 3,526 less kOtherEffectMaterials
    uint32_t streamed_textures = 14169;   // distinct textures of the 8 resource types the renderer lists at boot (docs/re/vfx.md 5)
    // RenderMaterialResources on the Grid effect in the archive: none (client 27410447 / kfc 1326332). The game makes Grid records by code at run time
    // (the building grid) from the same pool, so what is left of it while a world runs is not known here (Budget::grid_room_known).
    uint32_t grid_materials = 0;
    uint32_t decals = 52;                 // RenderDecal resources (client 27410447 / kfc 1326332)
};
struct Capacity {
    uint32_t vfx = 2048, meshes = 1024, curves = 16, sounds = 16;
    uint64_t mesh_bytes = 0x1100000;
    uint64_t mesh_margin = 16384;  // kept free: the allocator's own needs were not read
    uint32_t materials = 4096;            // Pbr materials alive at once (render system create, 0x103695). Over it a model silently doesn't draw
    uint32_t streamed_textures = 16383;   // 16,384 slots less slot 0. "too many streamed textures" is fatal at boot (0xb2fb0)
    uint32_t grid_materials = 128;        // the Grid effect's pool (renderer init, client 27410447 0x104dd8). Over it a model with one doesn't draw (state 4)
    uint32_t decals = 2048;               // the decal material table (app init parameters): every RenderDecal loaded takes one
};
constexpr uint32_t kOtherEffectMaterials = 55;  // TerraformingCursor 48, SkyTexture 7 (svn 1287369 and kfc 1326332)
struct BudgetNeed {
    uint32_t vfx = 0;
    std::set<Guid> meshes;
    uint64_t mesh_bytes = 0;
    std::set<std::string> sounds;
    std::set<Guid> curves;
    uint32_t materials = 0;
    uint32_t grid_materials = 0;              // transparent materials (effect Grid): their own pool, no textures
    uint32_t decals = 0;                      // RenderDecal resources: the decal material table
    std::set<std::string> streamed_textures;  // by content hash: the game shares a texture between materials the same way
};
class Budget {
public:
    explicit Budget(const GameCounts& game = {}, const Capacity& cap = {}) : game_(game), cap_(cap) {}
    // Adds `need` if every fatal pool fits, else adds nothing and says what is over. Overflowing Pbr or Grid material tables warns (not fatal in game, docs/re/vfx.md 5.1) and still admits `need`.
    bool try_add(const BudgetNeed& need, std::string* why, std::vector<std::string>* warnings = nullptr);
    uint32_t room_vfx() const { return left(cap_.vfx, game_.vfx + vfx_); }
    uint32_t room_meshes() const { return left(cap_.meshes, game_.meshes + static_cast<uint32_t>(meshes_.size())); }
    uint32_t room_sounds() const { return left(cap_.sounds, game_.sounds + static_cast<uint32_t>(sounds_.size())); }
    uint32_t room_curves() const { return left(cap_.curves, game_.curves + static_cast<uint32_t>(curves_.size())); }
    uint32_t room_materials() const { return left(cap_.materials, game_.materials + materials_); }
    // An upper bound: the game's own run-time Grid records (the building grid) share the pool, and how many it holds at once was not measured.
    uint32_t room_grid_materials() const { return left(cap_.grid_materials, game_.grid_materials + grid_materials_); }
    uint32_t room_decals() const { return left(cap_.decals, game_.decals + decals_); }
    static constexpr bool grid_room_known = false;
    uint32_t room_streamed_textures() const { return left(cap_.streamed_textures, game_.streamed_textures + static_cast<uint32_t>(streamed_.size())); }
    uint64_t room_mesh_bytes() const;
    uint32_t used_vfx() const { return vfx_; }
    uint32_t used_meshes() const { return static_cast<uint32_t>(meshes_.size()); }
    uint32_t used_sounds() const { return static_cast<uint32_t>(sounds_.size()); }
    uint32_t used_curves() const { return static_cast<uint32_t>(curves_.size()); }
    uint32_t used_materials() const { return materials_; }
    uint32_t used_grid_materials() const { return grid_materials_; }
    uint32_t used_decals() const { return decals_; }
    uint32_t used_streamed_textures() const { return static_cast<uint32_t>(streamed_.size()); }
    uint64_t used_mesh_bytes() const { return mesh_bytes_; }
    const GameCounts& game() const { return game_; }
    const Capacity& capacity() const { return cap_; }

private:
    static uint32_t left(uint32_t cap, uint32_t used) { return cap > used ? cap - used : 0; }
    GameCounts game_;
    Capacity cap_;
    uint32_t vfx_ = 0, materials_ = 0, grid_materials_ = 0, decals_ = 0;
    uint64_t mesh_bytes_ = 0;
    std::set<Guid> meshes_, curves_;
    std::set<std::string> sounds_, streamed_;
};

// ---- the starter modules: shaders/build/*.spv, embedded as they are ---------------------------------------------------------------
// Model (since 33.x): a ParticleBlock with a Model draws one game RenderModel per particle (shaders/kiln_model.hlsl).
// Decal (since 1.0): a DecalBlock appends one ground decal to the game's decal list (shaders/kiln_decal.hlsl).
// DecalGrass (since 1.0): the same for a decal with flattenGrass above 0: it also appends to the list the game's grass pass reads.
// Local variants use the same state, parameter and binding layouts. World layers keep their old shader hashes.
enum class Module { Emitter, Sprite, Light, Model, Decal, DecalGrass, SpriteLocal, ModelLocal };
inline constexpr std::array kModules = {Module::Emitter, Module::Sprite, Module::Light, Module::Model, Module::Decal, Module::DecalGrass,
                                        Module::SpriteLocal, Module::ModelLocal};
constexpr int kModuleCount = kModules.size();
struct ModuleInfo {
    const char* name;
    const uint8_t* data;
    size_t size;
    ContentHash hash;
};
const ModuleInfo& starter_module(Module m);
// SPIR-V <= 1.5, game capabilities and one entry with the execution mode for its consumer.
enum class ModuleTarget { Particle, SurfaceProbe, GridFragment };
std::string check_module(const uint8_t* data, size_t size, ModuleTarget target = ModuleTarget::Particle);

// ---- a mod's own particle hooks (ShaderBlock, level D; cook/shader.cpp, cook/spvlink.cpp, docs/kiln/modding/shaders.md) -------------
// A mod ships a *hook module*: SPIR-V of its hook functions only (kiln_hooks.hlsl + kiln_hooks_main.hlsl), never a whole particle module.
// The cook verifies it and links it into Kiln's own sprite (linkable_sprite()); what the game compiles is that linked module.
constexpr size_t kMaxModModuleBytes = 1u << 20;   // the linked module; the game's largest is 1.76 MB
constexpr uint64_t kHookBudget = 16384;           // instructions one hook call may run: its straight-line cost times the loop cap
struct HookLinkInfo {
    std::string abi;                 // the stamp's hook ABI, "" without one
    std::vector<std::string> hooks;  // "spawn", "update", "draw": those linked
    uint32_t instructions = 0;       // in the hook module's functions
    uint64_t cost = 0;               // the longest hook's straight-line instructions, callees counted at every call
    uint32_t loops = 0;              // loop headers in linked code, each capped
    uint32_t loop_cap = 0;           // loop header passes allowed per hook call (0: no loops)
    uint32_t clamped = 0;            // dynamic indices clamped
    size_t linked_size = 0;
};
using ModModuleInfo = HookLinkInfo;
// "kiln-vfx-hooks-<KILN_HOOKS_ABI>": an OpSourceExtension that kiln-vfxcook shader build writes into a hook module.
std::string hook_abi_marker();
// shaders/build/kiln_sprite_hooked.spv: Kiln's sprite with three empty, separate kiln_hook_* functions (the link points).
const ModuleInfo& linkable_sprite();
// Bounded file read before allocating the module's bytes (untrusted mod input).
bool read_mod_module(const std::string& path, Bytes* out, std::string* why);
// Verifies an untrusted hook module and links it into linkable_sprite(). "" = fine and *linked holds the module to serve; else why not.
std::string link_hook_module(const uint8_t* data, size_t size, Bytes* linked, HookLinkInfo* info);
// The same, for the cook and kiln-vfxcook shader check.
std::string check_mod_module(const uint8_t* data, size_t size, ModModuleInfo* info, Bytes* linked = nullptr);
// Writes this hook ABI's stamp into a hook module (replacing an older one). abi1: the stamp of hook ABI 1, for a module compiled
// against the KilnContext of 33.27 (KILN_CONTEXT_ABI1).
bool stamp_module(Bytes* spv, std::string* why, bool abi1 = false);

// ---- the modules' descriptor bindings per game build (cook/bindings.cpp, cook/bindings.json; vfx-cook.md "Binding layouts") ------------
// The particle modules bind descriptor sets of VfxUpdatePipelineLayout, whose lists vfx/vfx.gpc holds. bindings.json records every used
// binding's number, game name, type and stride per set and per layout. The key remains the hash of the whole set-1 list. Kiln can remap
// set 1; any change to another set or a binding's type/stride refuses the modules. The late check reads every used set's list.
struct GpcBinding {
    std::string name;
    uint8_t type = 0;     // keen::GraphicsDescriptorType
    uint32_t stride = 0;  // arraySizeOrBufferStride
};
// VfxUpdateDescriptorSetLayout's bindings in order out of a GpcResource's bytes. false: not there or malformed (nothing past `len` is read).
bool read_gpc_bindings(const uint8_t* gpc, size_t len, std::vector<GpcBinding>* out);
// The same for any descriptor-set layout named by the per-set contract.
bool read_gpc_bindings(const uint8_t* gpc, size_t len, const std::string& layout, std::vector<GpcBinding>* out);
// FNV-1a over each binding's name, a NUL, its type byte and its stride, in order: what bindings.json keys a layout by.
uint32_t binding_hash(const std::vector<GpcBinding>& list);
// Both at once. false: as read_gpc_bindings.
bool binding_hash_of_gpc(const uint8_t* gpc, size_t len, uint32_t* out, uint32_t* count);

struct BindingSlot {
    std::string name;
    uint8_t type = 0;
    uint32_t stride = 0, binding = 0;
    bool operator==(const BindingSlot&) const = default;
};
struct BindingSet {
    std::string layout;                         // the game's descriptor-set layout name
    std::map<std::string, BindingSlot> slots;    // only the bindings Kiln's modules use, by game name
    bool operator==(const BindingSet&) const = default;
};
struct BindingLayout {
    uint32_t hash = 0, count = 0;                // the whole set-1 list's hash and count
    std::string seen;                           // where it was measured, for people
    std::map<uint32_t, BindingSet> sets;          // every descriptor set the committed modules reference
};
struct BindingLayouts {
    uint32_t made_for = 0;                     // the layout the committed modules (shaders/build/*.spv) were compiled against
    std::vector<BindingLayout> layouts;        // oldest first
    std::map<std::string, uint32_t> builds;    // a client exe's sha256 (lower case) -> its layout's hash
    const BindingLayout* find(uint32_t hash) const;
    // The layout Kiln builds its modules for on this exe: its row's, else the newest (*listed says which). null: no layouts.
    const BindingLayout* for_build(const std::string& exe_sha256, bool* listed = nullptr) const;
};
// A bindings.json document, checked: every layout covers the same used sets and names; the madeFor contract covers every committed
// module binding exactly, with distinct numbers per set. Hashes are unique, madeFor and each build's layout are listed. false + why otherwise.
bool parse_binding_layouts(const std::string& text, BindingLayouts* out, std::string* why);
// The committed cook/bindings.json, embedded. If it doesn't parse (the tests prevent it) it has no layouts and the error says why.
const BindingLayouts& binding_layouts();
const std::string& binding_layouts_error();

// Kiln's particle modules for one layout: the committed modules with each slot's set-1 binding moved to its number on that layout. With
// nothing to move (every layout so far) they are the committed modules themselves, the same bytes and hashes.
struct ModuleSet {
    uint32_t layout = 0;                  // the layout they are for; 0: the committed modules, for the layout they were compiled against
    std::map<uint32_t, uint32_t> moves;   // set-1 binding in the committed modules -> on `layout`, for the slots whose number differs
    std::set<uint32_t> slots;             // every slot's binding in the committed modules
    Bytes code[kModuleCount];             // the starter modules with the moves (empty without moves), by Module
    ContentHash hash[kModuleCount];
    // The slots only the decal modules use (bindings 35 and 36) are judged alone: non-empty = why this layout can't take them. Decals
    // are then off and every other module is built as always.
    std::string decals_off;
    // The same for the slots of the grass list alone (bindings 11 and 12, kiln_decal_grass): decals then draw and flatten no grass.
    std::string grass_off;
    ModuleInfo starter(Module m) const;   // the module to serve: the committed one, or its moved copy
    // A mod's hooks linked into Kiln's sprite (link_hook_module): the same moves. false + why: a set-1 binding that is no slot.
    bool apply(Bytes* linked, std::string* why) const;
};
// false + why: `layout` lacks a used binding, changes a type/stride or a non-set-1 binding number, or a module binds an undeclared slot.
bool module_set_for(const BindingLayouts& all, const BindingLayout& layout, ModuleSet* out, std::string* why);
// Rewrites the Binding decorations of a module's set-1 variables by `moves`; each must be in `slots`. false + why otherwise.
bool move_bindings(Bytes* spv, const std::map<uint32_t, uint32_t>& moves, const std::set<uint32_t>& slots, std::string* why);
// Each (set, binding) a module decorates a variable with.
std::vector<std::pair<uint32_t, uint32_t>> module_bindings(const uint8_t* spv, size_t size);

// The late check: the game's list against the layout the served modules were built for (`built_for`, 0: the committed modules).
struct BindingCheck {
    bool found = false;                     // the list could be read
    uint32_t hash = 0, count = 0;
    const BindingLayout* layout = nullptr;  // the list's layout, when bindings.json lists its hash
    bool ok = false;                        // the served modules are valid on this list
    std::string why;                        // one line when not ok
    bool decals_ok = false;                 // the decal modules' own slots match too. false while ok: only decals are off
    std::string decals_why;                 // one line when the decal slots don't match
    bool grass_ok = false;                  // and the grass list's. false while decals_ok: only flattening grass is off
    std::string grass_why;
};
BindingCheck check_bindings(const BindingLayouts& all, uint32_t built_for, const uint8_t* gpc, size_t len);
BindingCheck check_binding_lists(const BindingLayouts& all, uint32_t built_for, const std::map<uint32_t, std::vector<GpcBinding>>& lists);

// ---- per-play parameters (KX_* in kiln_vfx_params.h): the same on every Kiln VFX ---------------------------------------------------
constexpr uint32_t kParamFloat = 0x90b5085du;  // DsTypeId VfxEffectParameterFloat
constexpr uint32_t kParamColor = 0x53039620u;  // DsTypeId VfxEffectParameterColor: RGBA8, sRGB
struct PlayParameter {
    const char* name;
    uint32_t hash;          // FNV-1a of the name, the game's rule
    uint32_t type;          // kParam*
    uint32_t offset, size;  // bytes in the 64-byte user block
};
const std::vector<PlayParameter>& play_parameters();
// defaultParameterData: white, factors 1, and the KX_MAGIC word.
Bytes play_defaults();

// ---- definition ----------------------------------------------------------------------------------------------------------------
struct Rangef {
    float min = 0, max = 0;
};
struct ParticleDef {
    uint32_t burst = 0;
    float rate = 0, duration = 0, delay = 0;
    bool has_duration = false, loop = false;
    bool speed_time = false; // "time": "speed": the emitter's clock runs at the play's speed (KE_FLAG_SPEED_TIME)
    bool local_space = false;  // "space": "local": particle state in the effect's own axes
    uint32_t max_count = 0;  // 0: derived
    Rangef life{1, 1}, speed{1, 1}, spin, roll;  // spin and roll in radians
    uint32_t spread = 0;     // KS_SPREAD_*
    float cone = 0;          // radians
    float spawn_radius = 0, drag = 0;
    uint32_t shape = 0;                 // KS_SHAPE_*; "spawnRadius" is a sphere
    float shape_size[3] = {0, 0, 0};    // KS_SHAPE_A, B, C
    bool align_velocity = false;        // "align": "velocity"
    bool align_ground = false, align_across = false;   // "align": "ground", "across" (its "alignAxis" goes into spin_axis)
    float stretch = 0;                  // metres per m/s
    float user[8] = {};                 // KS_USER: "shader".constants
    std::string shader;                 // a mod's own sprite module: a .spv in the mod folder (docs/kiln/modding/shaders.md); empty: Kiln's
    ContentHash shader_hash{};          // set by cook_mods once the module passed its checks; empty: Kiln's sprite draws it
    float accel[3] = {0, 0, 0};
    float size[8], alpha[8], color[8][3];
    std::string texture;     // relative to the mod folder; empty: the game's soft round glow (soft_glow_default), else white
    bool texture_linear = false;
    std::string material;    // a MaterialDef of this mod: the texture, tint and lit unless the particle says otherwise
    bool texture_set = false, color_set = false, lit_set = false;
    uint8_t address[3] = {0, 0, 0};  // keen::RenderSamplerAddressMode: Wrap
    uint32_t flip_columns = 0, flip_rows = 0;
    float flip_fps = 0;
    bool additive = false, lit = false, face_camera = true;
    std::string mesh = "quad";
    float depth_fade = 0, emissive = 0;
    // A model particle (api-appearance D, since 33.x): "model" names a game model as Kiln.GameModelRef's portable key
    // ("item:0x0000abcd", "prop:<template name>"); the particle draws it through kiln_model instead of a quad. model_guid is the
    // keen::RenderModel GUID the cook's model_of lookup gave. A client without one uses a sprite for this boot.
    std::string model;
    Guid model_guid;
    std::string fallback_texture;       // "fallbackTexture", or the normal soft glow when omitted
    bool fallback_linear = false, draw_fallback = false;
    float spin_axis[3] = {0, 1, 0};     // "spinAxis": unit, instance space; what spin and roll turn a model about, or a quad that
    bool has_spin_axis = false;         // doesn't face the camera (33.28: only a quad that says it gets KS_FLAG_SPIN_AXIS)
    bool orbit = false;                 // "orbit": circle the simulated position
    float orbit_axis[3] = {0, 1, 0};    // unit, instance space
    float orbit_radius = 0;             // metres
    Rangef orbit_rate;                  // radians per second
    float orbit_phase = 0;              // radians
    bool is_model() const { return !model.empty() && !draw_fallback; }  // drawn by kiln_model, not the sprite
    Module module() const {
        if (is_model()) return local_space ? Module::ModelLocal : Module::Model;
        return local_space ? Module::SpriteLocal : Module::Sprite;
    }
    ParticleDef();
};
struct LightDef {
    float lifetime = 0, fade_in = 0, fade_out = 0, radius = 6, brightness = 1, flicker = 0;
    float fog = 1;  // 0..1: how much it lights the game's volumetric fog (kiln#203). Stored as round((1 - fog) * 255) in KL_FLAGS bits 8-15; 1 stores nothing
    float color[3] = {1, 1, 1};
    float offset[3] = {0, 0, 0};
};
// A DecalBlock: the mod's own image flat on the ground (shaders/kiln_decal.hlsl, the game's decal list).
struct DecalDef {
    std::string texture, normal;  // PNGs in the mod's folder; no normal: a flat one
    float color[3] = {1, 1, 1};   // linear tint
    float alpha = 1;
    float size = 1, length = 0, depth = 0;  // metres: width, length (0: size), reach above and below (0: max(0.25, half the longer side))
    float lifetime = 0, fade_in = 0, fade_out = 0;
    Rangef rotation{0, 0};        // degrees about the surface normal
    float offset[3] = {0, 0, 0};
    float roughness = kDecalRoughness, metallic = 0;
    float max_slope = kDecalMaxSlope;  // degrees from flat, 5..180
    uint32_t surfaces = kDecalSurfacesDefault;
    float flatten_grass = 1.0f;   // 0..1: how far scattered grass under the painted part of the image goes down; 0: left alone (the default when surfaces leave out terrain)
};
struct VfxDef {
    std::string name;     // the block's name
    std::string id_name;  // what its id follows from: the oldest name ("was"), else the name
    std::string where;    // "blocks/x.json: vfx.name", for messages
    std::vector<ParticleDef> particles;
    std::optional<LightDef> light;
    std::vector<DecalDef> decals;
    std::string sound;    // counted in the budget; not written yet (needs kiln_sound, docs/re/vfx.md 3.6)
    float cull_min = 50, cull_max = 75;
    bool game_sprite = false;  // a diagnostic: draw with one of the game's own sprite modules (see kGameSpriteModules)
    ContentHash game_sprite_module{};  // which of those this game has; set by cook_mods
};

struct Diagnostics {
    std::vector<std::string> errors, warnings;
    std::vector<std::string> notes;  // what the author chose on purpose and should still hear about once (gameSpriteModule)
};

// A JSON document as blocks/*.json and kiln.mod.json are written: // and /* */ comments, a comma before } or ]. Discarded when invalid.
ojson parse_relaxed(const std::string& text);

// One block of the "vfx" section. false: something is wrong and d->errors says what, by block and field.
bool parse_block(const ojson& value, const std::string& name, const std::string& where, VfxDef* out, Diagnostics* d);

// ---- materials (docs/re/vfx.md 5, docs/kiln/modding/materials.md) -----------------------------------------------------------------
constexpr uint8_t kEffectPbr = 1;                // keen::RenderEffectId::Pbr
constexpr uint32_t kPbrSignature = 0x1220f31fu;  // the layout hash of keen::PbrRfxRenderMaterial
constexpr uint32_t kPbrBlockSize = 244;
// keen::RenderMaterialFlag. AlphaTested, DoubleSided, DisableShadows and HashedAlpha reach RenderMeshDrawData2.pipelineBits, which picks the pipeline.
constexpr uint8_t kMatAlphaTested = 1u << 1, kMatDoubleSided = 1u << 2, kMatDisableShadows = 1u << 3, kMatCanDissolve = 1u << 4, kMatTranslucent = 1u << 5,
                  kMatFoliage = 1u << 6, kMatHashedAlpha = 1u << 7;
// keen::PbrRfxRenderMaterialFlag
constexpr uint32_t kPbrDissolve = 1u << 0, kPbrHashedAlpha = 1u << 1, kPbrGradientMap = 1u << 2, kPbrSampleAo = 1u << 3, kPbrSampleOpacity = 1u << 4, kPbrContactShadows = 1u << 5,
                   kPbrAnisotropic = 1u << 6, kPbrFlipBackfaceNormals = 1u << 7, kPbrVertexAlpha = 1u << 8, kPbrDisableFrost = 1u << 9, kPbrDisableSnow = 1u << 10, kPbrDisableWetness = 1u << 11, kPbrFoliageTranslucency = 1u << 14;
// keen::PbrRfxRenderMaterial's fields
constexpr uint32_t kPbrAlbedoMap = 0x14, kPbrNormalMap = 0x1c, kPbrEmissiveMap = 0x24, kPbrParamsMap = 0x2c, kPbrHeightMap = 0x34, kPbrTexCoordScaling = 0x3c,
                   kPbrAnisotropyMap = 0x4c, kPbrAnisotropyStrength = 0x54, kPbrConstantReflectance = 0x5c,
                   kPbrLayerFeedback = 0x64, kPbrHeightBlendingRange = 0x8c, kPbrEmissiveSwizzle = 0x94, kPbrAlbedoSwizzle = 0x98, kPbrAoSwizzle = 0x9c,
                   kPbrTranslucencyStrength = 0xa0, kPbrEmissiveShaderData = 0xa8, kPbrDissolveColor = 0xd0, kPbrDissolveWidthInv = 0xdc, kPbrDissolveParam = 0xe0,
                   kPbrDissolveNoiseMap = 0xe4, kPbrDissolveNoiseTiling = 0xe8, kPbrDissolveFadeRange = 0xec, kPbrFlags = 0xf0;
// albedoTintShaderData[0]: enableLayerBitMask, then maskMaps[3]. Bit i is set exactly where mask i has an image, on all 579 of the game's
// materials that have masks (docs/re/vfx.md 5.2, 5.4).
constexpr uint32_t kPbrTintBits = 0x6c, kPbrTintMasks[3] = {0x70, 0x74, 0x78};
constexpr uint32_t kPbrTranslucencyMap = 0xa4;
constexpr uint32_t kSwizzleNone = 255;        // a vertex colour channel: none
constexpr uint32_t kDissolveNoiseMap = 2;     // the entry of g_renderNoiseMaps nearly all of the game's dissolving materials use
constexpr uint32_t kCategoryMaterialChain = 1840640251u, kCategoryMipTail = 1185060183u;  // content.category and mipTailContent.category on all 13,207 images
constexpr uint32_t kMaxFeedbackImages = 8;    // more is fatal in the loader: "SmallDynamicArray is out of elements"
constexpr uint32_t kMaxMipRanges = 16;        // more is fatal in the texture system
constexpr uint32_t kMaxMaterialTextureSide = 4096;      // tested side; larger power-of-two textures warn up to kMaxTextureFormatSide
// Format ceiling for PNG decode / streamed textures: stb_image RGBA8 uses signed 32-bit int byte counts (16384^2 * 4 = 1 GiB <= INT_MAX),
// 15 mip levels fit kMaxMipRanges (16), dimensions fit uint16_t, and Vulkan guarantees maxImageDimension2D <= 16384.
constexpr uint32_t kMaxTextureFormatSide = 16384;
constexpr uint32_t kMaxMaterialTextureHardSide = kMaxTextureFormatSide;
constexpr float kDefaultReflectance = 0.5028854608535767f;  // 3,070 of the game's 3,403

// ---- transparent surfaces (docs/re/shaders.md 2) --------------------------------------------------------------------------------------
// A material of kind "transparent" is a keen::GridRfxRenderMaterial on effect Grid with no flags: the one pair the game's model draws send to a
// transparent pass (GridRfx_Transparent_GpuCulling2_Instanced; no other pass takes effect Grid). Its models' meshes are P/8/none (tools/modelcook).
// The mod's surface shader runs in that pass once kiln.ui has qualified it (capability vfx.surface_transparent); until then, and whenever it cannot,
// the pass draws the game's own grid pattern from the same record in the material's colour.
constexpr uint8_t kEffectGrid = 6;                // keen::RenderEffectId::Grid
constexpr uint32_t kGridSignature = 0x81ea927au;  // the layout hash of keen::GridRfxRenderMaterial
constexpr uint32_t kGridBlockSize = 40;           // {float axisSize, float lineSize, float4 color0, float4 color1}
constexpr uint32_t kGridAxisSize = 0, kGridLineSize = 4, kGridColor0 = 8, kGridColor1 = 0x18;
constexpr uint32_t kGridWords = kGridBlockSize / 4;
// Kiln's own choice, not a game value: the stock pattern a record draws when no surface shader runs (thin axis lines, 10 % lines every metre and every
// five), before the tag goes into their low mantissa bits.
constexpr float kGridFallbackAxis = 0.5f, kGridFallbackLine = 0.9f, kGridFallbackAlpha = 0.5f;
// Bits of a record's axisSize and lineSize mantissas that carry its tag (kGridTagBits each): 2^(2 x kGridTagBits) - 1 transparent materials per start.
// Changing either moves those two floats by at most 2^-15 of their value.
constexpr uint32_t kGridTagBits = 8;
constexpr uint32_t kGridMaxTag = (1u << (2 * kGridTagBits)) - 1;
constexpr uint32_t kSurfaceMaxConstants = 16;  // shaderConstants: the hook ABI's constant block (4 float4), a format limit

// keen::PixelFormat
constexpr uint8_t kFormatBc1Unorm = 131, kFormatBc1Srgb = 132, kFormatBc4Unorm = 139, kFormatBc5Unorm = 141, kFormatBc7Unorm = 145, kFormatBc7Srgb = 146;
// 8 bytes a 4x4 block (BC1, BC4), else 16; mips of the sRGB formats are averaged in linear light.
constexpr uint32_t format_block_bytes(uint8_t f) { return f == kFormatBc1Unorm || f == kFormatBc1Srgb || f == kFormatBc4Unorm ? 8 : 16; }
constexpr bool format_srgb(uint8_t f) { return f == kFormatBc7Srgb || f == kFormatBc1Srgb; }

// A ResourceContentReference.
struct ContentRef {
    ContentHash hash;
    uint32_t category = 0, bundle = 0;
    uint64_t sort = 0;
};
struct StreamRange {
    uint32_t start = 0, count = 0;
};
// keen::RenderStreamedTexture
struct StreamedTexture {
    uint16_t width = 0, height = 0;
    uint8_t levels = 0, format = 0;
    ContentRef content, tail;
    std::vector<StreamRange> ranges;
    std::string debug_name;
};
struct MaterialImage {
    uint32_t data_offset = 0;
    StreamedTexture texture;
};
struct MaterialFeedback {
    uint32_t data_offset = 0;
    std::vector<uint32_t> images;
};
// keen::RenderMaterialResource, any effect
struct RenderMaterial {
    uint8_t effect = 0, flags = 0;
    Bytes data;
    uint32_t signature = 0;
    std::vector<MaterialImage> images;
    std::vector<MaterialFeedback> feedbacks;
    std::string debug_name;
};
Bytes write_material(const RenderMaterial& m);
bool read_material(const uint8_t* p, size_t n, RenderMaterial* out, std::string* why);

// ---- ground decals: keen::RenderDecal, one keen::RenderDataBlock -------------------------------------------------------------
// Every value below is what all 52 of the game's own decal records hold (client 27410447 / kfc 1326332).
constexpr uint32_t kDecalSignature = 0xfd52f8efu;       // typeSignatureHash
constexpr uint32_t kDecalBlockSize = 40;                // data: texture slots and the feedback slot (0: the loader fills them), mask, scatter
constexpr uint32_t kDecalAlbedoMap = 0x00, kDecalNormalMap = 0x04, kDecalRoughnessMap = 0x08, kDecalMetallicMap = 0x0c, kDecalScatterMap = 0x18,
                   kDecalFeedback = 0x1c, kDecalLayerMask = 0x20,
                   kDecalScatterScale = 0x24;          // scatterScaleFactor: 0 on every record without a scatter map
// The scatter map (flattenGrass): BC4, each side the image's or this, whichever is smaller, as the game's mostly are. 0 where the image
// is painted: the game multiplies the grass's size by it at full strength (docs/re/vfx.md 3.9).
constexpr uint32_t kDecalScatterSide = 64;
constexpr uint32_t kDecalTextureCategory = 5;           // keen::TextureStreamingCategory::Decal (a u16 and padding)
constexpr uint32_t kCategoryDecalChain = 2953869646u;   // content.category of every decal texture (its mip tail: kCategoryMipTail)
// `images` in patch order; their data_offset is the slot each texture's handle goes to.
Bytes write_render_decal(const std::vector<MaterialImage>& images, uint32_t layer_mask, const std::string& debug_name);

// RGBA8, top row first
struct RawImage {
    uint32_t w = 0, h = 0;
    Bytes px;
    bool subsurface = false;  // BC4 must preserve the boundary between full strength and thin
};

// A plain host file reader by default; boot.cpp supplies one that handles wide paths.
using ReadFile = std::function<bool(const std::string& utf8_path, Bytes* out, std::string* why)>;

// Why a file a mod names can't be read, when it isn't there: what a package holds (managed/Kiln.Sdk/Sdk/Kiln.Mod.targets).
inline constexpr const char* kNotInMod =
    "not in the mod's folder. Kiln.Sdk's build packs the files a JSON file of the mod names, the PNGs of textures/ and the folders content, assets, "
    "skills, quests, blocks, icons, impact, audio, vfx, models and registries: put the file there, or build the mod again with a newer Kiln.Sdk";
// A cache of encoded mip chains by key (kiln/data/vfx/cache). Either may be empty.
struct TextureCache {
    std::function<bool(const std::string& key, Bytes* out)> get;
    std::function<void(const std::string& key, const Bytes& data)> put;
};

struct SubsurfaceDef {
    subsurface::Params params;
    std::string thickness, mask;
    bool has_map() const { return !thickness.empty() || !mask.empty(); }
};

// One block of the "materials" section. Everything a kind sets is in `kind_defaults`, so a field written in the block always wins.
struct MaterialDef {
    std::string name, id_name, where, kind = "opaque";
    std::string albedo;                     // PNG, sRGB; alpha is what alphaTest cuts by
    float tint[3] = {1, 1, 1};              // linear; multiplies albedo, or is the albedo without a map
    std::string tint_mask;                  // PNG; R, G, B: where the instance's colours 0, 1 and 2 multiply the albedo (body colours, dyes)
    std::string normal;                     // PNG; R, G
    bool normal_y_down = false;
    float normal_strength = 1;
    std::string params;                     // PNG in the game's channels: R metallic, G roughness, B occlusion, A reflectance
    std::string metallic_roughness;         // PNG in glTF's channels: G roughness, B metallic
    std::string occlusion;                  // PNG; R
    bool has_roughness = false, has_metallic = false;
    float roughness = 0.7f, metallic = 0;   // the value without a map, a factor with one
    float reflectance = kDefaultReflectance;
    bool reflectance_from_params = false;   // params' alpha
    bool has_emissive = false;
    std::string emissive_map;               // PNG, sRGB
    float emissive_color[3] = {1, 1, 1};    // linear
    float emissive_strength = 1, emissive_exposure = 0.75f;
    bool alpha_test = false, hashed = false, double_sided = false, shadows = true, contact_shadows = true, frost = true, snow = true, wetness = true,
         vertex_color = false;
    bool gradient = false;                  // the albedo's red (linear) is the place on the instance's hair or beard gradient
    bool vertex_alpha = false;              // the vertex colour's alpha multiplies the albedo's
    bool flip_back_normals = true;          // with double_sided: turn the normal on the back
    std::string height;                     // PNG; R: where rain collects, 0 first and 1 never
    float anisotropy = 0;                   // the shine along the strands, 0..1: a factor with a map. 0: none, and no map
    std::string anisotropy_map;             // PNG, glTF's KHR_materials_anisotropy: R, G across the strands, B strength
    float anisotropy_rotation = 0;          // degrees, counter-clockwise, on the map's direction or on the tangent without one
    float alpha_cutoff = 0.5f;
    float translucent = 0;
    bool dissolve = false;
    float dissolve_color[3] = {1, 1, 1};
    float dissolve_width = 0.05f, dissolve_tiling = 0.5f, dissolve_fade = 0.3f;
    float uv_scale[2] = {1, 1};
    std::string shader;                     // kind "transparent": the mod-relative path of its compiled surface hook (.spv). Any other kind: refused
    std::vector<float> shader_constants;    // kind "transparent": finite numbers its hook reads, in order (kSurfaceMaxConstants at most)
    std::optional<SubsurfaceDef> scattering;
    bool edits = false;  // the GUID in replaces keeps its own material, with just this edit
    std::optional<Guid> replaces;           // a game material this one draws in place of: built under its GUID, served as an override
};
// The material is a transparent surface (effect Grid, a hook of its own) rather than one on the game's Pbr shaders.
inline bool is_surface(const MaterialDef& d) { return d.kind == "transparent"; }
// "6f…-…" (.NET Guid text) -> the game's byte order. false: not a GUID.
bool parse_guid(const std::string& text, Guid* out);
// The game's soft round glow (keen::RenderTextureResource, 2048x2048 BC7 sRGB, white all over, its alpha fading to nothing at
// its edge; 704 of the game's VFX on client 27234833 draw with it): what a sprite with no texture, material, flipbook or shader of its
// own draws with, clamped, instead of a hard white square (since 0.2.0-dev.32.37). Every client has it: it is the game's.
inline constexpr const char* kSoftGlowTexture = "ca679703-db31-473c-bc47-52f188bb8ff9";  // kiln-game-value: kept: a game texture GUID (data, any build that ships it)
Guid soft_glow_texture();
bool soft_glow_default(const ParticleDef& p);
// What a material block is registered under: the game material it replaces, else UUIDv5(<mod>:material:<id name>).
Guid material_guid(const MaterialDef& d, const std::string& mod);
bool parse_material(const ojson& value, const std::string& name, const std::string& where, MaterialDef* out, Diagnostics* d);
void material_flags(const MaterialDef& d, uint8_t* render, uint32_t* block);
// What the game draws a material with, by the flags: names in renderer/renderer.gpc. For reports and tests.
std::vector<std::string> material_pipelines(uint8_t render);
std::vector<std::string> material_pipelines(uint8_t render, uint8_t effect);

// A full mip chain in one block format, largest level first, with its streaming layout.
struct EncodedChain {
    uint32_t width = 0, height = 0, levels = 0;
    uint8_t format = 0;
    Bytes data;
    std::vector<StreamRange> ranges;
    size_t tail_start = 0;  // where the first level no range starts at begins
    std::string cache_key;  // the TextureCache key it is kept under (chain_cache_key); empty for a chain no cache saw
};
inline constexpr const char* kSubsurfaceEncoder = "-skin2";
inline constexpr const char* kEncoderVersion = "bc7-1";  // part of every texture cache key, and of the carry-over index
// The code that turns a material's definition and PNGs into the pixels of its maps. Part of the carry-over index and of the cache's
// bindings: a start after a Kiln update takes its materials from the cache only while this number is the one they were made with.
// Raise it when any of these gives other pixels for the same definition and files: decode_png, material_recipes and map_pixels
// (material.cpp), multiply_srgb, resize_image, solid_image, linear_to_srgb_byte, the mips (half), which block format a map gets, or how
// parse_material reads a field that reaches the pixels (a kind's defaults too). If it is not raised, players keep the old pictures for
// good. A field, kind or value that is new needs no raise: a Kiln that does not know it refuses the material, so no index holds one.
// Other bytes from the encoder raise kEncoderVersion instead. test_carry.cpp holds the hash of what fixed inputs give and fails when it
// moves. Raising it also stops the takeover of format 1 indexes.
inline constexpr uint32_t kMapsVersion = 1;
// The threads a parallel cook has free for one more level's block rows: its workers point at their pool's count, so that the encoder
// takes what is idle. Null (a caller on its own): the encoder uses up to 8 threads.
extern thread_local std::atomic<int>* t_encode_spare;
// The TextureCache key of a chain: the pixels' hash, the size, the format and the encoder's version.
std::string chain_cache_key(const ContentHash& pixels, uint32_t w, uint32_t h, uint8_t format);
// The chain encode_chain gives for the pixels whose key is `key`, from the cache alone (no pixels): false when the cache has no entry of the
// chain's size under that key (then the pixels have to be encoded, as encode_chain does).
bool chain_from_cache(const std::string& key, uint32_t w, uint32_t h, uint8_t format, const TextureCache& cache, EncodedChain* out);
struct MaterialMap {
    uint32_t slot = 0;  // kPbr*Map
    const char* what = "";
    EncodedChain chain;
};
// Reads a PNG the definition names. false: *why says what is wrong with the file.
using ImageLoader = std::function<bool(const std::string& rel, RawImage* out, std::string* why)>;
// One map of a material, with everything that goes into its pixels and nothing else: two materials of one mod with equal keys have the
// same map (kiln-vfx's build makes it once).
struct MapRecipe {
    enum class Kind { emissive, albedo, normal, params, packed, tint_mask, height, anisotropy, subsurface };  // a new one goes last: key() writes the number
    Kind kind = Kind::albedo;
    uint32_t slot = 0;  // kPbr*Map
    const char* what = "";
    uint8_t format = 0;
    std::string file[2];                  // what is read, in this order; empty: nothing (both: a constant). packed: metallicRoughness, occlusion
    const char* field[2] = {"", ""};      // the definition's field that names each file, for errors
    float value[4] = {0, 0, 0, 0};        // the numbers of the definition that reach the pixels (material.cpp)
    std::string key() const;              // kind, format, files and numbers: not the slot, the name or the fields
};
// A material's maps in the order the game's own materials list them.
std::vector<MapRecipe> material_recipes(const MaterialDef& d);
// The pixels of a map. false: *field is the field at fault and *why what is wrong with it.
bool map_pixels(const MapRecipe& r, const ImageLoader& load, RawImage* out, std::string* field, std::string* why);
// The maps of a material, built from what it names and from constants for what it doesn't: the game's shader reads albedo, normal and params unconditionally.
// Every map of material_recipes, a tint mask with nothing in it too (empty_tint_mask).
// false: *field is the field at fault and *why what is wrong with it.
bool material_maps(const MaterialDef& d, const ImageLoader& load, const TextureCache& cache, std::vector<MaterialMap>* out, std::string* field, std::string* why);
// What material_maps reads and makes for a definition, without reading a pixel (from material_recipes): the files it opens in the order it
// opens them (each once), and each map's slot, name and format in its order. The carry-over index is checked against this.
struct MaterialPlan {
    std::vector<std::string> inputs;
    struct Map {
        uint32_t slot;
        const char* what;
        uint8_t format;
    };
    std::vector<Map> maps;
};
MaterialPlan material_plan(const MaterialDef& d);
// The rule every path a block names must pass before a file is opened: relative, inside the mod's folder (pack.cpp).
bool safe_relative_path(const std::string& rel);
// The game has not loaded its resources when we cook. Only this small part comes from the mod.
struct MaterialEdit {
    uint32_t word = 0;
    std::optional<MaterialImage> image;
};
// At resources-ready. A false result leaves the original in place. Either result can have a warning.
bool apply_material_edit(const Bytes& original, const MaterialEdit& edit, Bytes* out, std::string* warning);

struct BuiltMaterial {
    Guid guid;
    Bytes resource;
    std::optional<MaterialEdit> edit;
    uint8_t render_flags = 0;
    uint32_t block_flags = 0;
    uint32_t tint_bits = 0;  // bit i: colour i of the instance has a mask
};
// A tint mask no pixel of which takes the colour. build_material leaves it out, with its bit: it takes no texture of the game's.
bool empty_tint_mask(const MaterialMap& map);
bool build_material(const MaterialDef& d, const std::string& mod, const std::vector<MaterialMap>& maps, BuiltMaterial* out, std::string* why);
// A decal's maps (slot = kDecal*Map): the image premultiplied by its alpha in linear light, the normal map (a flat one without), and
// constant roughness and metallic maps only where they differ from what the game takes without. false: as material_maps.
bool decal_maps(const DecalDef& d, const ImageLoader& load, const TextureCache& cache, std::vector<MaterialMap>* out, std::string* field, std::string* why);
struct BuiltDecal {
    Guid guid;
    Bytes resource;
};
// The RenderDecal of block.decals[index]. Its id follows from the block's oldest name and that index.
BuiltDecal build_decal(const VfxDef& block, size_t index, const std::string& mod, const std::vector<MaterialMap>& maps);
// A transparent surface's record: kGridBlockSize bytes, the stock pattern's sizes with `tag` (1..kGridMaxTag) in their low mantissa bits and the material's
// tint as two premultiplied colours. Finite and positive in every word whatever the tint, so the stock pattern can draw it.
Bytes grid_block(const MaterialDef& d, uint32_t tag);
// The tag grid_block wrote into a record, or 0 when the record is not one of Kiln's (sizes other than the fallback's, or a word that is not finite).
uint32_t grid_tag(const uint8_t* block, size_t n);
// A transparent surface's RenderMaterialResource: effect Grid, no flags, keen::GridRfxRenderMaterial data, no textures.
bool build_surface_material(const MaterialDef& d, const std::string& mod, uint32_t tag, BuiltMaterial* out, std::string* why);

// ---- a transparent material's own hook (cook/spvlink.cpp "transparent surfaces", shaders/kiln_surface*.hlsl, docs/kiln/modding/materials.md)
// A mod ships a *surface hook module*: SPIR-V of one function, kiln_surface_hook (kiln_surface.hlsl + kiln_surface_main.hlsl), stamped
// "kiln-vfx-surface-<KILN_SURFACE_ABI>" by kiln-vfxcook surface build. The cook verifies it as it does a particle hook module and links
// every material's hook into Kiln's own surface module (linkable_surface()): one switch over the start's tags, each case holding its
// material's whole Grid record, tint and constants. That module's kiln_surface_dispatch is what goes into the game's Grid shader.
constexpr size_t kMaxSurfaceModuleBytes = 16u << 20;  // the linked surface module: the driver compiles all of it when the game creates the Grid pass
constexpr uint32_t kMaxSurfaceIdBound = 0x3fffff;     // SPIR-V's universal limit on the id bound (spec 2.17), which every consumer takes
struct SurfaceCase {
    uint32_t tag = 0;                            // grid_block's tag, 1..kGridMaxTag, one per case
    uint32_t record[kGridWords] = {};            // the Grid record as the cook wrote it: the shader draws only for exactly these words
    float tint[3] = {1, 1, 1};                   // linear
    float constants[kSurfaceMaxConstants] = {};  // shaderConstants, 0 past the list
    Bytes hook;                                  // the stamped surface hook module
    std::string owner;                           // "<mod>: material <name>", for messages
};
struct SurfaceLinkInfo {
    uint32_t cases = 0, hooks = 0;  // materials, and the distinct hook modules among them (each linked once)
    std::vector<HookLinkInfo> per_hook;
    size_t linked_size = 0;
};
// "kiln-vfx-surface-<KILN_SURFACE_ABI>": the OpSourceExtension kiln-vfxcook surface build writes into a surface hook module.
std::string surface_abi_marker();
// shaders/build/surface/kiln_surface_linkable.spv: Kiln's surface module with its link point and the two functions the cook writes.
const ModuleInfo& linkable_surface();
// Verifies an untrusted surface hook module and links it alone (one case, tag 1). "" = fine, and *linked holds that module.
std::string check_surface_hook(const uint8_t* data, size_t size, HookLinkInfo* info, Bytes* linked = nullptr);
// Kiln's surface module with every case: "" = fine (*linked is empty for no cases); else why not, naming the case's owner.
std::string link_surface_module(const std::vector<SurfaceCase>& cases, Bytes* linked, SurfaceLinkInfo* info = nullptr);
// Writes this surface ABI's stamp into a hook module (replacing any Kiln stamp).
bool stamp_surface_module(Bytes* spv, std::string* why);

// The game's Grid fragment shader with kiln_surface_dispatch grafted in (kiln.ui asks for it through kiln.internal.vfx.surface when the game
// creates that shader; docs/re/shaders.md 3). grafted: *out holds the shader, which draws a Kiln record's hook colour and every other record
// exactly as before. not_grid: fs is another shader (why says what didn't match). refused: it is the Grid shader's interface, but its code or
// the surface module is not what the graft knows; the game's shader stays as it is.
enum class GridGraft : uint8_t { grafted, not_grid, refused };
struct GridGraftInfo {
    GridGraft verdict = GridGraft::not_grid;
    std::string why;
    uint32_t functions = 0;  // taken from the surface module: kiln_surface_dispatch and what it calls
    uint32_t privates = 0;   // its private variables (loop counters), added to the entry point's interface
    uint32_t bound = 0;      // the result's id bound
};
GridGraftInfo graft_grid_surface(const uint32_t* fs, size_t fs_words, const uint8_t* surface, size_t surface_size, std::vector<uint32_t>* out);

// ---- what comes out ------------------------------------------------------------------------------------------------------------
struct ServedBlob {
    ContentHash hash;
    Bytes data;
    std::string what;
    std::string mod{};  // the mod it was cooked for, the first one when mods share it; empty: Kiln's own
};
struct ServedResource {
    Guid guid;
    uint32_t type = 0;
    Bytes data;
    std::string what;
    bool override = false;  // replaces a game resource of this GUID (a material's "replaces"): served as an override, not a new key
    std::string mod;        // originating mod. Material overrides use its owner; VFX retain it for admission failures
    bool standby = false;   // with override: an earlier mod in the load order replaces the same material; this one draws only if that one unloads
    std::optional<MaterialEdit> edit = {};  // boot only: data waits for the game's bytes
};

struct BuiltTexture {
    Guid guid;
    Bytes resource, blob;
    ContentHash hash;
    uint32_t width = 0, height = 0, levels = 0, ranges = 0;  // ranges: mipChainContentRanges
};

// PNG -> BC7 mip chain -> RenderTextureResource. Power of two, kMinTextureSide..kMaxTextureFormatSide, or it says why not.
bool build_texture(const Bytes& png, const std::string& mod, const std::string& rel, bool linear, const TextureCache& cache, BuiltTexture* out,
                   std::string* why);

// The size of the picture decode_png would make, from the file's header. false: not a PNG.
bool png_size(const Bytes& png, uint32_t* w, uint32_t* h);
// A PNG's pixels. Power of two, kMinTextureSide..max_side, or it says why not.
bool decode_png(const Bytes& png, uint32_t max_side, RawImage* out, std::string* why, uint32_t warn_side = 0, std::string* warning = nullptr);
// A resized copy, for maps of one material that differ in size. Bilinear.
RawImage resize_image(const RawImage& s, uint32_t w, uint32_t h);
constexpr uint32_t kSolidTextureSide = 16;  // the game's constant maps are this size
RawImage solid_image(uint8_t r, uint8_t g, uint8_t b, uint8_t a);
uint8_t linear_to_srgb_byte(float linear);
// Multiplies colour in linear light, as a shader multiplying a texture would; alpha stays.
void multiply_srgb(RawImage* image, const float linear[3]);
// Colour times alpha in linear light, stored as sRGB again; alpha stays.
void premultiply_srgb(RawImage* image);
// A full chain in a format above: mips averaged (colour in linear light when srgb), encoded on every core up to 8. Cached by the pixels.
EncodedChain encode_chain(const RawImage& image, uint8_t format, const TextureCache& cache);

// The mesh every sprite uses unless it says otherwise. Built from docs/re/vfx.md 2.5's numbers. Blob sizes are multiples of 28: the game
// computes vertex offsets as allocation offset / 28, so any other size would shift every mesh loaded after it.
struct BuiltMesh {
    Guid guid;
    Bytes resource, blob;
    ContentHash hash;
    uint32_t vertices = 0, indices = 0;
};
bool builtin_mesh(const std::string& name, BuiltMesh* out);
// 28*V + 2*I padded to a multiple of 28. Exposed for lint and tests.
Bytes pad_mesh_blob(Bytes blob);

// How long a one-shot runs. What an emitter with "time": "speed" takes to spawn everything depends on the play's speed; its last particles
// then live as long as ever.
struct PlayLength {
    float fixed = 0;                    // seconds, whatever the speed
    float emission = 0, after = 0;      // of the emitters on the play's clock: the longest delay and duration at speed 1, and the longest rest
    // Seconds at that speed. Below 1/KX_MAX_FACTOR (0 too, where such an emitter stands still) it counts as that: an effect that nobody stops has an end.
    float at(float speed) const;
};

// The bytes of one VfxResource, with `mesh_of` and `tex_of` giving the GUIDs of what a particle names.
struct BuiltVfx {
    Guid guid;
    Bytes resource;
    uint32_t entries = 0, emitters = 0, kill_time = 0, max_count_total = 0;
    float stop_after = -1;   // seconds until Kiln should stop a one-shot play. < 0: it runs until stopped
    PlayLength length;       // the same, for a play at any speed
    bool loops = false;
};
// `modules`: the module set its particles name (null: the committed modules). `decal_guids`: the RenderDecal of each of def.decals.
bool build_vfx(const VfxDef& def, const std::string& mod, const std::function<Guid(const ParticleDef&)>& mesh_of,
               const std::function<Guid(const ParticleDef&)>& tex_of, BuiltVfx* out, std::string* why, const ModuleSet* modules = nullptr,
               const std::vector<Guid>& decal_guids = {});

// ---- a whole set of mods ---------------------------------------------------------------------------------------------------------
struct ModInput {
    std::string id;   // the manifest's id
    std::string name = {};  // the manifest's name, for lines a player reads; empty: the id
    std::string dir;  // UTF-8, the mod's folder: textures are relative to it
    std::string side = "both", clients = "mod";
    // (file name for messages, text of a blocks/*.json or a pending definition)
    std::vector<std::pair<std::string, std::string>> documents;
    // The same kind of text, read only so a particle can name a material of its mod: a definition from code comes alone, and its mod's data files are here.
    std::vector<std::string> lookup_documents;
};
struct BuiltBlock {
    std::string mod, name;
    Guid guid;
    uint32_t entries = 0, emitters = 0, kill_time = 0;
    uint32_t decals = 0;  // ground decals it draws (0 when they are off)
    bool flattens = false;  // one of them flattens grass: it draws with kiln_decal_grass
    float stop_after = -1;
    PlayLength length;
    bool loops = false;
    uint64_t definition = 0;  // a hash of the block's JSON: a same definition need not be rebuilt
};
struct BuiltMaterialBlock {
    std::string mod, name;
    Guid guid;
    uint8_t render_flags = 0;
    uint32_t block_flags = 0;
    uint32_t tint_bits = 0;  // BuiltMaterial's
    uint32_t textures = 0;
    uint64_t definition = 0;  // hash of the parsed surface fields for Grid, the block JSON for Pbr
    bool replaces = false;  // built under a game material's GUID, served as an override
    uint8_t effect = kEffectPbr;  // kEffectGrid: a transparent surface
    uint32_t tag = 0;             // a transparent surface's tag in this start (grid_block), 1..kGridMaxTag; 0 for any other
    std::string shader;           // a transparent surface's hook, as the block names it
    std::vector<float> constants; // and the numbers it reads
    std::array<uint32_t, kGridWords> record{};  // a transparent surface's keen::GridRfxRenderMaterial words, as served
    bool hook = false;            // a transparent surface whose hook is linked into CookResult.surface_module (else it draws the stock grid in its tint)
    ContentHash hook_hash{};      // with hook: the hash of the hook module's bytes (a definition from code compares it with the boot build's)
    bool subsurface = false;
    bool edits = false;
};
// What one material block was built from and into (kiln-vfx's boot build records it): its definition (the hash of its block's JSON,
// as BuiltMaterialBlock.definition), every file it read with the hash of that file's bytes, and what the build gave that a report or the
// budget reads. A later cook of the same mod, block name and definition whose files still have those bytes gets exactly this from
// material_maps and build_material (they are deterministic in those inputs), so it can take it without decoding a texture.
struct MaterialRecord {
    std::string mod, name;
    uint64_t definition = 0;
    std::vector<std::pair<std::string, ContentHash>> files;  // the path the block names (relative to the mod's folder) -> its bytes' hash
    Guid guid;
    uint8_t render_flags = 0;
    uint32_t block_flags = 0;
    uint32_t tint_bits = 0;
    uint32_t textures = 0;
    std::vector<ContentHash> chains;  // the encoded chain of each map the material has: the budget counts streamed textures by it
    // For a later start (kiln-vfx's carry-over index, carry.cpp): the definition itself, and each map as material_maps made it (a
    // tint mask with nothing in it too, which the material then leaves out), by the key its chain has in the texture cache.
    std::string definition_text;
    struct Map {
        uint32_t slot = 0;
        std::string what;
        uint32_t width = 0, height = 0;
        uint8_t format = 0;
        std::string key;
    };
    std::vector<Map> maps;
    uint32_t age = 0;  // starts since it was last built or carried (the index drops old ones)
    bool subsurface = false;
};

// ---- the carry-over index (kiln-vfx: <data>/vfx/cache/index.json, carry.cpp) ----------------------------------------------------
// The material records of the last starts, so that a start whose mods did not change takes each material's maps from the texture cache
// instead of decoding its textures, also the first start after a Kiln update. The header says only what a record's maps depend on: the
// index format, the encoder and the code that makes the maps (kEncoderVersion, kMapsVersion). Not the Kiln version, the game build or
// the side: none of them reaches a map's pixels. An index of another of the three is not used at all. Each record is used only after
// its files hash the same (prepare.cpp), and only when the cache holds the binding of those very inputs and the chains it names.
// Format 1 (Kiln 0.2.0-dev.27 to 33.30) named the Kiln build, the game build and the side instead of the maps' code. All those releases
// made maps the way kMapsVersion 1 does, so it is read as an index of that number, and not at all once the number is raised.
constexpr uint32_t kCarryIndexFormat = 2;
constexpr size_t kCarryIndexMaxBytes = 16u << 20, kCarryIndexMaxRecords = 4096;
constexpr uint32_t kCarryIndexMaxAge = 8;  // a record no start used in this many starts is dropped
std::string carry_index_json(const std::vector<MaterialRecord>& records);
// false (and *why) for anything that is not a well-formed index this build can use; then *out is empty.
bool read_carry_index(const std::string& text, std::vector<MaterialRecord>* out, std::string* why);
// The index to write after a start: this start's records, then the earlier index's records of blocks this start did not have, a start
// older; none older than kCarryIndexMaxAge, at most kCarryIndexMaxRecords (this start's first).
std::vector<MaterialRecord> carry_merge(const std::vector<MaterialRecord>& now, const std::vector<MaterialRecord>& before);
// The threads a cook takes on a machine with that many: all but two, which stay free for the rest, but never under four where there are
// four (with two, a first build on a CPU of four took 1.6 times as long). 0 (not known): one.
unsigned cook_threads(unsigned cores);
// What a cook made from one of a mod's files (a particle texture, a particle shader), for a later cook of this process: define_json, which
// defines the effects of a mod's data files again one by one, takes it from the boot build's while the file is the same, instead of
// encoding the texture or verifying and linking the shader again. Facts only, no pixels and no module: the boot build serves those.
struct FileRecord {
    uint64_t size = 0;
    int64_t time = 0;  // size and write time when it was read: while both stay, the file is not read again (0: not known)
    ContentHash file;  // of its bytes: they decide when size or time differ
    // a particle texture
    Guid guid;
    uint32_t width = 0, height = 0, levels = 0, ranges = 0;
    // a particle shader: the module linked into Kiln's sprite, and what the cook said about it
    ContentHash module;
    std::string note;
};
struct FileRecords {
    mutable std::mutex mu;
    std::map<std::string, FileRecord> by_key;  // under mu
    bool get(const std::string& key, FileRecord* out) const {
        std::lock_guard lk(mu);
        const auto it = by_key.find(key);
        if (it == by_key.end()) return false;
        *out = it->second;
        return true;
    }
    void put(const std::string& key, FileRecord r) {
        std::lock_guard lk(mu);
        try {  // a record is a hint for later: losing it (out of memory) costs only that
            by_key[key] = std::move(r);
        } catch (...) {
        }
    }
    void clear() {
        std::lock_guard lk(mu);
        by_key.clear();
    }
};
struct CookOptions {
    GameCounts game;
    Capacity capacity;
    ReadFile read_file;   // default: std::ifstream
    TextureCache cache;
    std::function<bool(const ContentHash&)> game_has_blob;  // empty: unknown, so what needs a game blob is refused
    std::function<bool(const Guid&)> game_has_material;  // boot: authoritative game keys, not the assets override map; empty: offline/unknown
    bool skip_vfx = false, skip_materials = false;          // what the fingerprint turned off
    std::string skip_surfaces;                              // non-empty: why transparent materials are off this start (the fingerprint's surface layouts)
    // Non-empty: why ground decals are off this start (kiln/config/vfx.json "decals": false, the fingerprint's decal layouts, or the
    // decal list's binding slots). Effects are built without their decals; an effect that is only decals is not built.
    std::string skip_decals;
    // Non-empty: why decals flatten no grass this start: they are built as with flattenGrass 0. The module set's grass_off (and a
    // grass module that fails its check) does the same.
    std::string skip_grass;
    // A transparent surface's tag: one the boot build gave the same mod's block of the same definition (a definition from code then reports what is
    // served), else the next from first_surface_tag. Empty: every tag is new. Tags are this start's: a record's tag says which hook draws it.
    std::function<uint32_t(const std::string& mod, const std::string& name, uint64_t definition)> known_surface_tag;
    uint32_t first_surface_tag = 1;
    bool skip_shaders = false;                              // kiln/config/vfx.json "shaders": false: mods' own modules fall back to Kiln's sprite
    // The modules for the game's binding layout (boot: the running build's, ModuleSet). Null: the committed modules. Not owned.
    const ModuleSet* modules = nullptr;
    std::set<std::string> skip_shader_mods;                 // "skipShaderMods": the same for these mods only
    // Materials are checked and built on several threads (prepare.cpp): at most `threads` of them, 0 for cook_threads. The result is
    // the same whatever the number and the order. read_file, cache.get and cache.put are called from those threads at once; progress and
    // the lookups below (known_material, carried_material) one call at a time, from any of them; record_material from the caller's only.
    // carried_material's record has to stay as it is until the cook ends; known_material's only until its next call.
    unsigned threads = 0;
    // Called as each material is looked at and as it is finished, before each mod's VFX block, and about once a second while the cook
    // waits for its materials (kiln-vfx's boot: kiln.log and progress.json's detail). mod: its id (the last one looked at while waiting),
    // nth/mods: which of the mods, kind: "VFX", "material" or "material as the last start built it", name: the block (empty while
    // waiting). done/total: for materials, how many of all the mods' materials are finished; for VFX, the blocks of that mod before
    // this one. Empty: nothing.
    std::function<void(const std::string& mod, size_t nth, size_t mods, const char* kind, const std::string& name, size_t done, size_t total)> progress;
    // Each material built from its textures, as it was built, in the order of the mods and their blocks (the boot build keeps them).
    std::function<void(const MaterialRecord&)> record_material;
    // A record for this mod, block and definition, or null (define_json asks the boot build's). With one whose every file still has the
    // recorded bytes, the material is not built again: what it gives is taken from the record, and its textures are not served in the
    // result (CookResult.materials_reused counts it). Everything else (parsing, warnings, budget, report) runs as for a built one.
    std::function<const MaterialRecord*(const std::string& mod, const std::string& name, uint64_t definition)> known_material;
    // A record of an earlier start (kiln-vfx's carry-over index) for this mod, block and definition text, or null. With one whose every
    // file still has the recorded bytes and whose every chain the texture cache still holds, the material's maps are taken from the cache
    // without decoding or hashing a pixel, and the material is built from them as always (CookResult.materials_carried counts it). Anything
    // missing: built in full as without a record (carry_notes says why).
    std::function<const MaterialRecord*(const std::string& mod, const std::string& name, const std::string& definition)> carried_material;
    // A model particle's model (ParticleDef::model, a portable GameModelRef key) -> the keen::RenderModel GUID its `models` patch point
    // names (kiln-vfx: model_particle.cpp, learned through kiln.internal.model_ref and carried to later starts). ModelAnswer::Known with
    // the GUID. Unknown means not learned yet, Refused means no drawable model (why says what). Both draw a fallback sprite.
    // An empty callback means no client renderer (dedicated server or offline tool), so there is no model or sprite lookup.
    enum class ModelAnswer { Known, Unknown, Refused };
    std::function<ModelAnswer(const std::string& key, Guid* model, std::string* why)> model_of;
    // The particle textures and shaders of mods' files (FileRecord), by mod, folder and file. kiln-vfx's boot build fills `record_files`,
    // its definitions from code read `known_files`. A file taken from a record adds nothing to the result's blobs and resources (the boot
    // build serves it); the report and the VFX are the same. Never `known_files` for a result that is served: size and write time miss a
    // file replaced by one with both the same, which must not reach what the game draws. Not owned; null: every file is built.
    FileRecords* record_files = nullptr;
    const FileRecords* known_files = nullptr;
};
struct CookResult {
    std::vector<ServedBlob> blobs;
    std::vector<ServedResource> resources;  // meshes and textures come before the VFX that name them
    std::vector<BuiltBlock> blocks;
    std::vector<BuiltMaterialBlock> materials;
    std::vector<std::string> errors, warnings, notes;
    std::vector<std::string> refused_mods;  // refused by the budget or a manifest rule, whole
    std::map<std::string, std::vector<std::string>> mod_errors;  // mod id -> its errors and refusals (a boot generation's required mods)
    uint32_t mods_with_vfx = 0;
    uint32_t mod_modules = 0;                // mods' own particle modules served
    uint32_t used_vfx = 0, used_meshes = 0, used_sounds = 0, used_curves = 0, used_materials = 0, used_streamed_textures = 0, used_grid_materials = 0;
    uint32_t used_decals = 0;
    uint32_t materials_built = 0, materials_reused = 0;  // built from their textures; taken from a MaterialRecord
    uint32_t materials_carried = 0;                      // maps from the texture cache by a carried MaterialRecord
    uint32_t textures_built = 0, textures_reused = 0;    // particle textures built (encoded or read from the cache); taken from a FileRecord
    uint32_t shaders_linked = 0, shaders_reused = 0;     // the same for mods' particle shaders, verified and linked
    std::vector<std::string> carry_notes;                // why a material with a carried record was built in full
    uint64_t used_mesh_bytes = 0;
    // Kiln's surface module with every transparent material whose hook passed (link_surface_module); empty: none. Not served as a blob: the
    // game's Grid shader is to take its dispatch.
    Bytes surface_module;
    SurfaceLinkInfo surface;
    // Every texture served for mods' effects (their particles' PNGs): what the game's effect texture pool has to hold.
    std::vector<kvx::texpool::Texture> effect_textures;
    // Every VFX served for mods, with what it takes in the game's effect data store: the store is made that much bigger (data_store.h).
    std::vector<kvx::datastore::Effect> effect_data;
    GameCounts game;
    Capacity capacity;
};
CookResult cook_mods(const std::vector<ModInput>& mods, const CookOptions& opt);

// The result as JSON: blocks with their GUIDs and timing, errors, warnings, notes, refusals, the budget.
ojson report_json(const CookResult& r);

// ---- fingerprint ----------------------------------------------------------------------------------------------------------------
// The modules and the builder were made against these layouts (client 26430625, svn 1287369). A difference turns mod particles off and
// says so. Game VFX and playing them from code are not affected.
struct LayoutExpect {
    const char* name;
    uint32_t type_hash;
    uint32_t layout;
};
const std::vector<LayoutExpect>& expected_layouts();
// The same for what materials are written against. A change here turns off new materials, and particles stay on.
const std::vector<LayoutExpect>& material_layouts();
// The same for transparent surfaces: the Grid record, the model, mesh and draw records its route reads, and the enums it is chosen by. A change here
// turns off transparent materials only; Pbr materials and particles stay on.
const std::vector<LayoutExpect>& surface_layouts();
// The same for ground decals: the RenderDecal resource and its data block, the decal list's record and the VFX patch point that names one.
// A change here turns off decals only.
const std::vector<LayoutExpect>& decal_layouts();
// GUID of vfx/vfx.gpc (its binding list: binding_layouts above)
Guid vfx_gpc_guid();

struct LayoutFound {
    const char* name;
    uint32_t expected = 0, found = 0;  // found 0: the record was not there
};
// A view of a PE image laid out by RVA. `base`: the pointers inside it are absolute at this base (the actual base in the running process,
// the preferred one in a file loaded by load_pe_file).
struct ImageView {
    const uint8_t* image = nullptr;
    size_t size = 0;
    uint64_t base = 0;
};
// Finds the game's reflection records for expected_layouts() (the record layout is in tools/kfc/kfc/refl.py) and reads their layout hashes.
// Reads .data and .rdata only; nothing there needs the game's static init to have run.
std::vector<LayoutFound> read_layouts(const ImageView& img);
std::vector<LayoutFound> read_layouts(const ImageView& img, const std::vector<LayoutExpect>& want);
bool load_pe_file(const std::string& path, Bytes* image, uint64_t* base, std::string* why);
// "" when every layout matches, else one line naming each difference.
std::string compare_layouts(const std::vector<LayoutFound>& found);

// Type bundles of a KFC4 directory (<game>/enshrouded.kfc): the count and layout hash per resource type, read from the tables, no
// decompression. Gives the budget the real number of game VFX, meshes and curves on whatever build this is.
struct KfcBundle {
    uint32_t layout = 0, count = 0;
};
bool read_kfc_bundles(const std::string& path, std::map<uint32_t, KfcBundle>* out, std::string* why);
// Original part-zero material keys for replacement admission at boot and in an offline cook with --kfc.
bool read_game_materials(const std::string& path, std::set<Guid>* out);
// Whether the directory lists a content blob.
bool kfc_has_content(const std::string& path, const ContentHash& hash);
// GameCounts for this game: counts from the bundles, the rest from the values measured on the build GameCounts names.
GameCounts game_counts_from(const std::map<uint32_t, KfcBundle>& bundles);

}  // namespace kvb
