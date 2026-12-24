// SPDX-License-Identifier: MIT
// A set of mods -> everything to serve. One mod's mistakes stay its own: a wrong block is dropped by name, a mod over the budget is refused
// whole and says which limit, and none of it can reach the game's fatal paths.
#include <algorithm>
#include <cstring>
#include <cctype>
#include <deque>
#include <filesystem>
#include <fstream>
#include <sstream>

#include "../shaders/kiln_vfx_params.h"
#include "vfxcook.h"

namespace kvb {
namespace {

namespace fs = std::filesystem;

fs::path to_path(const std::string& utf8) { return fs::path(std::u8string(reinterpret_cast<const char8_t*>(utf8.data()), utf8.size())); }

bool host_read(const std::string& path, Bytes* out, std::string* why) {
    std::ifstream f(to_path(path), std::ios::binary);
    if (!f) {
        *why = "can't open it";
        return false;
    }
    out->assign(std::istreambuf_iterator<char>(f), {});
    return true;
}

// Relative, forward or back slashes, no "..", inside the mod's folder: the rule kiln.assets has for manifests.
bool safe_rel(const std::string& rel) {
    if (rel.empty() || rel[0] == '/' || rel[0] == '\\' || rel.find(':') != std::string::npos) return false;
    std::string part;
    for (size_t i = 0; i <= rel.size(); ++i) {
        const char c = i < rel.size() ? rel[i] : '/';
        if (c == '/' || c == '\\') {
            if (part == "..") return false;
            part.clear();
        } else {
            part += c;
        }
    }
    return true;
}

uint64_t fnv64(const std::string& s) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (unsigned char c : s) h = (h ^ c) * 0x100000001b3ull;
    return h;
}

struct Shared {
    std::set<std::string> blobs;  // content hash text
    std::set<Guid> resources;
    bool modules = false;
    bool model_module = false;  // kiln_model: served with the first VFX that has a model particle, never for quads alone
    bool decal_module = false;  // kiln_decal: the same, with the first VFX that has a decal
    bool grass_module = false;  // kiln_decal_grass: the same, with the first decal that flattens grass
};

void add_blob(CookResult& r, Shared& sh, const ContentHash& h, const uint8_t* data, size_t size, const std::string& what) {
    if (!sh.blobs.insert(content_hash_text(h)).second) return;
    r.blobs.push_back({h, Bytes(data, data + size), what});
}
void add_resource(CookResult& r, Shared& sh, const Guid& g, uint32_t type, Bytes data, const std::string& what, bool override = false,
                  const std::string& mod = {}) {
    const bool fresh = sh.resources.insert(g).second;
    // A second replacement of the same game material is kept on standby (kiln.vfx serves it if the first one's mod unloads); anything else
    // under a GUID that is taken is dropped.
    if (!fresh && !override) return;
    r.resources.push_back({g, type, std::move(data), what, override, mod, !fresh});
}

}  // namespace

ojson parse_relaxed(const std::string& text) {
    // The vendored JSON parser takes comments but not trailing commas, so those go first. Strings and comments are copied untouched.
    std::string s;
    s.reserve(text.size());
    size_t last_comma = std::string::npos;  // where a comma was written, if only whitespace or comments have followed
    for (size_t i = 0; i < text.size(); ++i) {
        const char c = text[i];
        if (c == '"') {
            last_comma = std::string::npos;
            s += c;
            for (++i; i < text.size(); ++i) {
                s += text[i];
                if (text[i] == '\\' && i + 1 < text.size()) s += text[++i];
                else if (text[i] == '"') break;
            }
        } else if (c == '/' && i + 1 < text.size() && text[i + 1] == '/') {
            for (; i < text.size() && text[i] != '\n'; ++i) s += text[i];
            if (i < text.size()) s += '\n';
        } else if (c == '/' && i + 1 < text.size() && text[i + 1] == '*') {
            const size_t end = text.find("*/", i + 2);
            const size_t stop = end == std::string::npos ? text.size() : end + 2;
            s.append(text, i, stop - i);
            i = stop - 1;
        } else if (c == '}' || c == ']') {
            if (last_comma != std::string::npos) s[last_comma] = ' ';
            last_comma = std::string::npos;
            s += c;
        } else if (c == ',') {
            last_comma = s.size();
            s += c;
        } else {
            if (!std::isspace(static_cast<unsigned char>(c))) last_comma = std::string::npos;
            s += c;
        }
    }
    return ojson::parse(s, nullptr, false, /*ignore_comments=*/true);
}

bool safe_relative_path(const std::string& rel) { return safe_rel(rel); }

// The cache name under which a full build binds one of a material's maps to the chain it made: from everything that makes that map's pixels
// (the encoder, the definition text, the map's place, slot and format, and every input file of the material with the hash of its bytes, in
// material_plan's order). A carry looks it up from this start's definition and this start's hashes of the files, so a record of the index
// cannot point a material at chains another input made; the entry is a cache entry like a chain (its own checksum, rebuilt when wrong).
std::string bind_key(const std::string& definition, size_t index, uint32_t slot, uint8_t format, const std::vector<std::pair<std::string, ContentHash>>& files) {
    std::string s = std::string("kiln-vfx material map\n") + kEncoderVersion + "\n" + definition + "\n" + std::to_string(index) + " " + std::to_string(slot) + " " +
                    std::to_string(format) + "\n";
    for (const auto& [rel, hash] : files) s += rel + '\0' + content_hash_text(hash) + "\n";
    return "bind-" + content_hash_text(content_hash(s.data(), s.size()));
}

CookResult cook_mods(const std::vector<ModInput>& mods, const CookOptions& opt) {
    CookResult out;
    out.game = opt.game;
    out.capacity = opt.capacity;
    const ReadFile read = opt.read_file ? opt.read_file : ReadFile(host_read);
    Budget budget(opt.game, opt.capacity);
    auto refuse_mod = [&out](const std::string& id, const std::string& why) {
        out.refused_mods.push_back(why);
        out.mod_errors[id].push_back(why);
    };

    // A bad module is a fatal compile in the game: refuse everything before it can get there. The modules are those of the game's binding
    // layout (opt.modules, cook/bindings.cpp), else the committed ones.
    // A bad decal module costs the decals alone, a bad grass one only the grass under them.
    std::string skip_decals = opt.skip_decals;
    std::string skip_grass = !opt.skip_grass.empty() || !opt.modules ? opt.skip_grass : opt.modules->grass_off;
    for (Module m : {Module::Emitter, Module::Sprite, Module::Light, Module::Model, Module::Decal, Module::DecalGrass}) {
        if (m == Module::DecalGrass && !skip_grass.empty()) continue;   // not served, and not moved for this layout
        const ModuleInfo info = opt.modules ? opt.modules->starter(m) : starter_module(m);
        const std::string bad = check_module(info.data, info.size);
        if (!bad.empty() && m == Module::Decal) {
            if (skip_decals.empty()) skip_decals = std::string("starter module ") + info.name + ": " + bad;
        } else if (!bad.empty() && m == Module::DecalGrass) {
            skip_grass = std::string("starter module ") + info.name + ": " + bad;
        } else if (!bad.empty()) {
            out.errors.push_back(std::string("starter module ") + info.name + ": " + bad + ": no Kiln VFX this session");
            return out;
        }
    }

    const auto supported_format = [](const ojson& doc) {
        return !doc.contains("format") || (doc["format"].is_number_integer() && doc["format"] == 1);
    };
    const auto valid_target = [&](const MaterialDef& m) { return !m.replaces || !opt.game_has_material || opt.game_has_material(*m.replaces); };
    Shared shared;
    std::map<std::string, BuiltMesh> meshes;  // built-ins used so far
    std::set<std::string> seen_mods;
    // Transparent surfaces get their tags in the order they are built (the load order, then each mod's blocks): one per material this start, never 0,
    // never reused. A mod refused afterwards leaves a gap, which costs nothing.
    uint32_t next_surface_tag = std::max<uint32_t>(1, opt.first_surface_tag);
    std::vector<SurfaceCase> surface_cases;  // served transparent materials whose hooks passed, linked into one module at the end
    std::vector<size_t> surface_case_of;     // each case's index in out.materials
    std::set<Guid> counted_meshes;
    bool said_no_grass = false;

    size_t nth = 0;
    for (const ModInput& mod : mods) {
        ++nth;
        if (!seen_mods.insert(mod.id).second) {
            out.warnings.push_back("mod " + mod.id + ": listed twice, the second is ignored");
            continue;
        }
        Diagnostics diag;
        struct Block {
            VfxDef def;
            uint64_t definition = 0;
        };
        std::vector<Block> blocks;
        std::set<std::string> names;
        std::set<Guid> ids;
        struct MaterialBlock {
            MaterialDef def;
            uint64_t definition = 0;
            std::string definition_text;
        };
        std::vector<MaterialBlock> material_blocks;
        std::map<std::string, const MaterialDef*> material_named;
        std::set<Guid> material_ids;
        for (const auto& [file, text] : mod.documents) {
            const ojson doc = parse_relaxed(text);
            if (doc.is_discarded() || !doc.is_object()) {
                diag.errors.push_back(mod.id + ": " + file + ": not valid JSON");
                continue;
            }
            const auto mat = doc.find("materials");
            if (mat != doc.end() && !opt.skip_materials) {
                if (!supported_format(doc)) {
                    diag.errors.push_back(mod.id + ": " + file + ": format " + doc["format"].dump() + ": this Kiln reads format 1");
                } else if (!mat->is_object()) {
                    diag.errors.push_back(mod.id + ": " + file + ": materials: expected an object of blocks by name");
                } else {
                    for (auto it = mat->begin(); it != mat->end(); ++it) {
                        const std::string where = mod.id + ": " + file + ": materials." + it.key();
                        MaterialBlock b;
                        if (!parse_material(it.value(), it.key(), where, &b.def, &diag)) continue;
                        if (!valid_target(b.def)) {
                            diag.errors.push_back(where + ".replaces: not a material of this game build (mod-defined materials cannot be replaced)");
                            continue;
                        }
                        if (std::any_of(material_blocks.begin(), material_blocks.end(), [&](const MaterialBlock& o) { return o.def.name == it.key(); })) {
                            diag.warnings.push_back(where + ": a block of this name is already defined; the first stays");
                            continue;
                        }
                        if (!material_ids.insert(material_guid(b.def, mod.id)).second) {
                            diag.errors.push_back(where + (b.def.replaces ? ": another block of this mod replaces the same game material" : ": \"was\" names the id of another block"));
                            continue;
                        }
                        // Compare a surface defined from code with the parsed values at boot. JSON field order, a comment
                        // or equivalent numeric/colour spelling must not make a served tag pending. Pbr carry keys use the file.
                        const auto& m = b.def;
                        b.definition_text = is_surface(m)
                            ? ojson::array({m.kind, m.name, m.id_name, m.shader, m.tint[0], m.tint[1], m.tint[2], m.shader_constants}).dump()
                            : it.value().dump();
                        b.definition = fnv64(b.definition_text);
                        material_blocks.push_back(std::move(b));
                    }
                }
            }
            const auto sec = doc.find("vfx");
            if (sec == doc.end() || opt.skip_vfx) continue;
            if (!supported_format(doc)) {
                diag.errors.push_back(mod.id + ": " + file + ": format " + doc["format"].dump() + ": this Kiln reads format 1");
                continue;
            }
            if (!sec->is_object()) {
                diag.errors.push_back(mod.id + ": " + file + ": vfx: expected an object of blocks by name");
                continue;
            }
            for (auto it = sec->begin(); it != sec->end(); ++it) {
                const std::string where = mod.id + ": " + file + ": vfx." + it.key();
                Block b;
                if (!parse_block(it.value(), it.key(), where, &b.def, &diag)) continue;
                if (!names.insert(it.key()).second) {
                    // The same definition coming again (a pending copy of a block in blocks/) is fine; another is a mistake.
                    diag.warnings.push_back(where + ": a block of this name is already defined; the first stays");
                    continue;
                }
                if (!ids.insert(block_id(mod.id, "vfx", b.def.id_name)).second) {
                    diag.errors.push_back(where + ": \"was\" names the id of another block");
                    continue;
                }
                b.definition = fnv64(it.value().dump());
                blocks.push_back(std::move(b));
            }
        }
        if (!blocks.empty() || !material_blocks.empty() || !diag.errors.empty()) ++out.mods_with_vfx;
        for (const MaterialBlock& m : material_blocks) material_named[m.def.name] = &m.def;
        // Particle lookup for code or disabled materials follows boot admission. The normal build reports the errors.
        std::deque<MaterialDef> looked_up;
        if (!blocks.empty()) {
            Diagnostics ignored;
            const auto look_in = [&](const std::string& text) {
                const ojson doc = parse_relaxed(text);
                if (!doc.is_object() || !supported_format(doc) || !doc.contains("materials") || !doc["materials"].is_object()) return;
                for (auto it = doc["materials"].begin(); it != doc["materials"].end(); ++it) {
                    MaterialDef def;
                    if (material_named.count(it.key()) || !parse_material(it.value(), it.key(), "", &def, &ignored)) continue;
                    if (!valid_target(def) || !material_ids.insert(material_guid(def, mod.id)).second) continue;
                    material_named[it.key()] = &looked_up.emplace_back(std::move(def));
                }
            };
            for (const std::string& text : mod.lookup_documents) look_in(text);
            if (opt.skip_materials)
                for (const auto& [file, text] : mod.documents) look_in(text);
        }

        auto finish = [&] {
            for (const std::string& e : diag.errors) out.mod_errors[mod.id].push_back(e);
            for (const std::string& e : diag.errors) out.errors.push_back(e);
            for (const std::string& w : diag.warnings) out.warnings.push_back(w);
            for (const std::string& n : diag.notes) out.notes.push_back(n);
        };
        if (blocks.empty() && material_blocks.empty()) {
            finish();
            continue;
        }
        // A manifest rule (lint KL208 says it first): a new VFX or material has to be on every client that may see it.
        if (mod.side == "server") {
            diag.warnings.push_back(mod.id + ": side \"server\": clients never load this mod, so its " + std::to_string(blocks.size()) + " VFX block(s) and " + std::to_string(material_blocks.size()) + " material(s) are skipped");
            finish();
            continue;
        }
        if (mod.side != "client" && mod.clients != "mod") {
            refuse_mod(mod.id, mod.id + ": a new VFX or material needs \"clients\": \"mod\" (it has \"" + mod.clients + "\"): players without the mod could be sent an effect their game aborts on");
            finish();
            continue;
        }
        // A particle that names a material takes its albedo, its tint and light from it, as far as it says nothing itself. A sprite draws with the game's
        // transparent shaders, so the rest of a material has no meaning there.
        for (Block& b : blocks)
            for (size_t i = 0; i < b.def.particles.size(); ++i) {
                ParticleDef& p = b.def.particles[i];
                if (p.material.empty()) continue;
                const auto found = material_named.find(p.material);
                if (found == material_named.end()) {
                    diag.errors.push_back(b.def.where + ".particles[" + std::to_string(i) + "].material: \"" + p.material + "\" is no material of this mod");
                    continue;
                }
                const MaterialDef& m = *found->second;
                if (is_surface(m)) {
                    diag.errors.push_back(b.def.where + ".particles[" + std::to_string(i) + "].material: \"" + p.material +
                                          "\" is a transparent surface: it has no texture or light for a particle to take. Give the particle its own texture and color");
                    continue;
                }
                if (!p.texture_set) {
                    p.texture = m.albedo;
                    p.texture_linear = false;
                }
                if (!p.color_set)
                    for (auto& c : p.color)
                        for (int k = 0; k < 3; ++k) c[k] *= m.tint[k];
                if (!p.lit_set) p.lit = true;
            }

        // A mod's own particle hooks (ShaderBlock), verified and linked into Kiln's sprite (cook/spvlink.cpp). Any problem draws the particle with
        // Kiln's sprite instead, with a warning: the block keeps its id and still shows, and the game never compiles a module that failed a check.
        std::map<std::string, Bytes> mod_modules;  // by path, those that passed
        for (Block& b : blocks)
            for (size_t i = 0; i < b.def.particles.size(); ++i) {
                ParticleDef& p = b.def.particles[i];
                if (p.shader.empty()) continue;
                const std::string at = b.def.where + ".particles[" + std::to_string(i) + "].shader: " + p.shader + ": ";
                std::string why;
                if (b.def.game_sprite) why = "gameSpriteModule draws with the game's module, so this one isn't used";
                else if (opt.skip_shaders) why = "mods' own particle shaders are off (kiln/config/vfx.json \"shaders\": false)";
                else if (opt.skip_shader_mods.count(mod.id)) why = "this mod's particle shaders are off (kiln/config/vfx.json \"skipShaderMods\")";
                else if (!safe_rel(p.shader)) why = "must be relative, inside the mod's folder";
                if (why.empty() && !mod_modules.count(p.shader)) {
                    Bytes code;
                    Bytes linked;
                    ModModuleInfo info;
                    if (!read_mod_module(mod.dir + "/" + p.shader, &code, &why)) why = "can't read it (" + why + ")";
                    else if (std::string bad = check_mod_module(code.data(), code.size(), &info, &linked); !bad.empty()) why = bad;
                    else if (std::string moved; opt.modules && !opt.modules->apply(&linked, &moved))
                        why = "Kiln's sprite could not be placed on this game's binding layout (" + moved + ")";
                    else {
                        // What the game compiles is Kiln's sprite with the verified hooks linked in, never the mod's bytes.
                        std::string hooks;
                        for (const std::string& h : info.hooks) hooks += (hooks.empty() ? "" : ", ") + h;
                        diag.notes.push_back(mod.id + ": " + p.shader + ": hooks " + hooks + " linked into Kiln's sprite (" + std::to_string(info.cost) +
                                             " instructions" + (info.loop_cap ? ", loops capped at " + std::to_string(info.loop_cap) + " passes" : "") + ")");
                        mod_modules[p.shader] = std::move(linked);
                    }
                }
                if (!why.empty()) {
                    diag.warnings.push_back(at + why + ": Kiln's own sprite draws this particle instead");
                    continue;
                }
                const Bytes& code = mod_modules.at(p.shader);
                p.shader_hash = content_hash(code.data(), code.size());
            }

        // A model particle's model: the keen::RenderModel GUID kiln-vfx learned for its key while a world ran (model_particle.cpp), carried to
        // this start. The game registers VFX only here, before a world can answer a new key. Choose the sprite before resource
        // admission so its mesh, image, emitter state and module all match. Keep the block identity and the learner's key.
        for (Block& b : blocks)
            for (size_t i = 0; i < b.def.particles.size(); ++i) {
                ParticleDef& p = b.def.particles[i];
                if (p.model.empty() || !opt.model_of) continue;  // no model source (a dedicated server, which draws none): no patch, no warning
                const std::string at = b.def.where + ".particles[" + std::to_string(i) + "].model: " + p.model + ": ";
                std::string why;
                Guid g;
                const CookOptions::ModelAnswer answer = opt.model_of(p.model, &g, &why);
                if (answer == CookOptions::ModelAnswer::Known && g != Guid{}) {
                    p.model_guid = g;
                    continue;
                }
                p.draw_fallback = true;
                p.texture = p.fallback_texture;
                p.texture_linear = p.fallback_linear;
                if (answer == CookOptions::ModelAnswer::Refused)
                    diag.warnings.push_back(at + (why.empty() ? std::string("no rigid model") : why) + ": using the fallback sprite");
                else
                    diag.warnings.push_back(at + (why.empty() ? std::string("not known on this start") : why) +
                                            ": using the fallback sprite. A model learned in a world draws from the next start");
            }

        // PNGs that materials and decals name, decoded once per mod.
        std::map<std::string, RawImage> decoded;
        std::map<std::string, ContentHash> file_hash;  // the bytes of each file read, by the path a block names
        std::vector<std::string>* reading = nullptr;   // the files the material being built reads (record_material)
        const ImageLoader load_image = [&](const std::string& rel, RawImage* image, std::string* why) {
            if (reading) reading->push_back(rel);
            const auto got = decoded.find(rel);
            if (got != decoded.end()) {
                *image = got->second;
                return true;
            }
            Bytes png;
            if (!safe_rel(rel)) {
                *why = "must be relative, inside the mod's folder";
                return false;
            }
            if (!read(mod.dir + "/" + rel, &png, why)) {
                *why = "can't read it (" + *why + ")";
                return false;
            }
            if (opt.record_material) file_hash[rel] = content_hash(png.data(), png.size());
            std::string tex_warn;
            if (!decode_png(png, kMaxMaterialTextureHardSide, image, why, kMaxMaterialTextureSide, &tex_warn)) return false;
            if (!tex_warn.empty()) diag.warnings.push_back(mod.id + ": " + rel + ": " + tex_warn);
            decoded[rel] = *image;
            return true;
        };
        // Textures, meshes and the VFX of this mod, kept aside until the budget says yes.
        std::map<std::string, BuiltTexture> textures;
        std::vector<BuiltBlock> built_blocks;
        std::vector<std::pair<Guid, Bytes>> built_vfx;
        std::vector<std::string> vfx_names;
        BudgetNeed need;
        std::vector<std::string> used_meshes, used_textures;
        bool uses_model_module = false, uses_decal_module = false, uses_grass_module = false;
        struct DecalBuilt {
            BuiltDecal built;
            std::vector<MaterialMap> maps;
            std::string what;
        };
        std::vector<DecalBuilt> built_decals;
        size_t built_n = 0;
        const size_t built_total = blocks.size() + material_blocks.size();
        const auto say = [&](const char* kind, const std::string& name) {
            if (opt.progress) opt.progress(mod.id, nth, mods.size(), kind, name, built_n, built_total);
            ++built_n;
        };
        for (Block& b : blocks) {
            say("VFX", b.def.name);
            bool bad = false;
            // It has said which material isn't there, or can't be a particle's.
            if (std::any_of(b.def.particles.begin(), b.def.particles.end(), [&](const ParticleDef& p) {
                    if (p.material.empty()) return false;
                    const auto found = material_named.find(p.material);
                    return found == material_named.end() || is_surface(*found->second);
                }))
                continue;
            if (b.def.game_sprite) {
                const auto has = [&](const ContentHash& h) { return opt.game_has_blob && opt.game_has_blob(h); };
                const auto found = std::find_if(std::begin(kGameSpriteModules), std::end(kGameSpriteModules), has);
                // A pipeline whose blob the game can't find is fatal, so a game update that changes this module must only lose the diagnostic.
                if (found == std::end(kGameSpriteModules)) {
                    diag.errors.push_back(b.def.where + ".gameSpriteModule: the game's sprite module is not in this game: this block is skipped");
                    continue;
                }
                b.def.game_sprite_module = *found;
            }
            for (size_t i = 0; i < b.def.particles.size() && !bad; ++i) {
                ParticleDef& p = b.def.particles[i];
                if (p.texture.empty()) continue;
                const std::string key = p.texture + (p.texture_linear ? "#linear" : "");
                if (textures.count(key)) continue;
                std::string why;
                Bytes png;
                const std::string path = mod.dir + "/" + p.texture;
                if (!safe_rel(p.texture)) why = "must be relative, inside the mod's folder";
                else if (!read(path, &png, &why)) why = "can't read it (" + why + ")";
                BuiltTexture t;
                if (why.empty()) build_texture(png, mod.id, p.texture, p.texture_linear, opt.cache, &t, &why);
                if (!why.empty()) {
                    if (p.draw_fallback) {
                        diag.warnings.push_back(b.def.where + ".particles[" + std::to_string(i) + "].fallbackTexture: " + p.texture + ": " + why +
                                                ": using the soft glow");
                        p.texture.clear();
                        continue;
                    }
                    diag.errors.push_back(b.def.where + ".particles[" + std::to_string(i) + "].texture: " + p.texture + ": " + why);
                    bad = true;
                    break;
                }
                if (std::max(t.width, t.height) > kMaxTextureSide) {
                    diag.warnings.push_back(b.def.where + ".particles[" + std::to_string(i) + "]." +
                                            (p.draw_fallback ? "fallbackTexture: " : "texture: ") + p.texture + " is " +
                                            std::to_string(t.width) + "x" + std::to_string(t.height) + " (above " +
                                            std::to_string(kMaxTextureSide) + ": heavy on the effect texture pool; using it anyway)");
                }
                textures[key] = std::move(t);
            }
            if (bad) continue;
            // Only a size that can't divide into the grid is detectable: nothing in a PNG says whether it holds frames at all.
            for (size_t i = 0; i < b.def.particles.size(); ++i) {
                const ParticleDef& p = b.def.particles[i];
                if (p.texture.empty() || !p.flip_columns) continue;
                const BuiltTexture& t = textures.at(p.texture + (p.texture_linear ? "#linear" : ""));
                if (t.width % p.flip_columns || t.height % p.flip_rows)
                    diag.warnings.push_back(b.def.where + ".particles[" + std::to_string(i) + "].flipbook: " + std::to_string(t.width) + "x" + std::to_string(t.height) + " doesn't divide into " +
                                            std::to_string(p.flip_columns) + " columns and " + std::to_string(p.flip_rows) + " rows: frames will be cut");
            }
            for (const ParticleDef& p : b.def.particles)
                if (!p.is_model() && !meshes.count(p.mesh)) {
                    BuiltMesh m;
                    if (builtin_mesh(p.mesh, &m)) meshes[p.mesh] = std::move(m);
                }
            // Its decals: left out when they are off this start, so the rest of the effect still plays.
            if (!b.def.decals.empty() && !skip_decals.empty()) {
                if (b.def.particles.empty() && !b.def.light) {
                    diag.errors.push_back(b.def.where + ": not built: it is only ground decals, and they are off this start (" + skip_decals + ")");
                    continue;
                }
                diag.warnings.push_back(b.def.where + ".decals: ground decals are off this start (" + skip_decals + "): the rest of the effect plays");
                b.def.decals.clear();
            }
            // Flattening grass off this start: those decals are built as with flattenGrass 0. Said once.
            if (!skip_grass.empty())
                for (DecalDef& d : b.def.decals) {
                    if (d.flatten_grass <= 0) continue;
                    d.flatten_grass = 0;
                    if (!said_no_grass)
                        out.warnings.push_back("ground decals don't flatten grass this start (" + skip_grass + "): they draw as always");
                    said_no_grass = true;
                }
            std::vector<DecalBuilt> decals;
            std::vector<Guid> decal_guids;
            for (size_t i = 0; i < b.def.decals.size() && !bad; ++i) {
                DecalBuilt d;
                std::string field, why;
                if (!decal_maps(b.def.decals[i], load_image, opt.cache, &d.maps, &field, &why)) {
                    diag.errors.push_back(b.def.where + ".decals[" + std::to_string(i) + "]." + field + ": " + why);
                    bad = true;
                    break;
                }
                d.built = build_decal(b.def, i, mod.id, d.maps);
                d.what = mod.id + " decal " + b.def.name + " " + std::to_string(i);
                decal_guids.push_back(d.built.guid);
                decals.push_back(std::move(d));
            }
            if (bad) continue;
            BuiltVfx v;
            std::string why;
            const auto mesh_of = [&](const ParticleDef& p) { return meshes.at(p.mesh).guid; };
            const auto tex_of = [&](const ParticleDef& p) { return textures.at(p.texture + (p.texture_linear ? "#linear" : "")).guid; };
            if (!build_vfx(b.def, mod.id, mesh_of, tex_of, &v, &why, opt.modules, decal_guids)) {
                diag.errors.push_back(b.def.where + ": " + why);
                continue;
            }
            need.decals += static_cast<uint32_t>(decals.size());
            for (DecalBuilt& d : decals) {
                for (const MaterialMap& map : d.maps)
                    need.streamed_textures.insert(content_hash_text(content_hash(map.chain.data.data(), map.chain.data.size())));
                built_decals.push_back(std::move(d));
            }
            for (const DecalDef& d : b.def.decals) (d.flatten_grass > 0 ? uses_grass_module : uses_decal_module) = true;
            ++need.vfx;
            for (const ParticleDef& p : b.def.particles) {
                if (p.is_model()) continue;  // the game's own model: no Kiln mesh
                const BuiltMesh& m = meshes.at(p.mesh);
                if (need.meshes.insert(m.guid).second) used_meshes.push_back(p.mesh);
            }
            if (!b.def.sound.empty()) need.sounds.insert(b.def.sound);
            BuiltBlock info;
            info.mod = mod.id;
            info.name = b.def.name;
            info.guid = v.guid;
            info.entries = v.entries;
            info.emitters = v.emitters;
            info.kill_time = v.kill_time;
            info.decals = static_cast<uint32_t>(b.def.decals.size());
            info.flattens = std::any_of(b.def.decals.begin(), b.def.decals.end(), [](const DecalDef& d) { return d.flatten_grass > 0; });
            info.stop_after = v.stop_after;
            info.length = v.length;
            info.loops = v.loops;
            info.definition = b.definition;
            built_blocks.push_back(info);
            built_vfx.emplace_back(v.guid, std::move(v.resource));
            uses_model_module |= std::any_of(b.def.particles.begin(), b.def.particles.end(), [](const ParticleDef& p) { return p.is_model(); });
            vfx_names.push_back(mod.id + ":" + b.def.name);
        }
        // Materials: their textures are encoded here, and nothing is kept until the budget says yes.
        struct MaterialBuilt {
            BuiltMaterial built;
            std::vector<MaterialMap> maps;
            BuiltMaterialBlock info;
            std::vector<ContentHash> reused_chains;  // taken from a MaterialRecord: no maps, these hashes
            bool reused = false;
            std::optional<SurfaceCase> surface;      // a transparent surface whose hook passed: linked once the mod is served
        };
        std::vector<MaterialBuilt> built_materials;
        // A record of the boot build for this block, whose every file still has the recorded bytes (read and hashed here: an edited, missing
        // or unreadable file is a miss, and the block is built from its textures as before).
        const auto reusable = [&](const MaterialBlock& b) -> const MaterialRecord* {
            if (!opt.known_material) return nullptr;
            const MaterialRecord* r = opt.known_material(mod.id, b.def.name, b.definition);
            if (!r || r->mod != mod.id || r->name != b.def.name || r->definition != b.definition) return nullptr;
            for (const auto& [rel, hash] : r->files) {
                Bytes png;
                std::string ignored;
                if (!safe_rel(rel) || !read(mod.dir + "/" + rel, &png, &ignored) || !(content_hash(png.data(), png.size()) == hash)) return nullptr;
            }
            return r;
        };
        // A carried record (an earlier start's index; a hint, never trusted): used only when it is exactly what this definition makes in this
        // start (the files material_plan says it opens, in that order, each with the recorded bytes now; the maps material_plan says it makes,
        // in that order, slot, name and format) and the texture cache holds every one of its chains. The maps are collected aside and handed
        // over only when all of them came from the cache: anything less and nothing of the record is kept (the material builds in full, as
        // without the index). Null: build in full (*note says why). Any failure here, out of memory included, is a miss.
        const auto carried = [&](const MaterialBlock& b, std::vector<MaterialMap>* maps, std::string* note) -> const MaterialRecord* {
            if (!opt.carried_material) return nullptr;
            try {
                const MaterialRecord* r = opt.carried_material(mod.id, b.def.name, b.definition_text);
                if (!r) {
                    *note = "not built at an earlier start (or its definition changed)";
                    return nullptr;
                }
                if (r->mod != mod.id || r->name != b.def.name || r->definition_text != b.definition_text) {
                    *note = "its record is for another definition";
                    return nullptr;
                }
                const MaterialPlan plan = material_plan(b.def);
                bool same = r->files.size() == plan.inputs.size() && r->maps.size() == plan.maps.size();
                for (size_t i = 0; same && i < plan.inputs.size(); ++i) same = r->files[i].first == plan.inputs[i] && safe_rel(plan.inputs[i]);
                for (size_t i = 0; same && i < plan.maps.size(); ++i)
                    same = r->maps[i].slot == plan.maps[i].slot && r->maps[i].what == plan.maps[i].what && r->maps[i].format == plan.maps[i].format;
                if (!same) {
                    *note = "its record does not match what the definition reads and makes";
                    return nullptr;
                }
                for (const auto& [rel, hash] : r->files) {
                    Bytes png;
                    std::string ignored;
                    if (!read(mod.dir + "/" + rel, &png, &ignored)) {
                        *note = rel + " cannot be read";
                        return nullptr;
                    }
                    if (!(content_hash(png.data(), png.size()) == hash)) {
                        *note = rel + " changed";
                        return nullptr;
                    }
                }
                std::vector<MaterialMap> got;
                for (size_t i = 0; i < r->maps.size(); ++i) {
                    const MaterialRecord::Map& rm = r->maps[i];
                    // The record's key is only a claim: the binding a full build of these very inputs left in the cache must name it.
                    // It is looked up under a name made from this start's definition and file bytes, never from the record.
                    Bytes bound;
                    if (!opt.cache.get || !opt.cache.get(bind_key(b.definition_text, i, plan.maps[i].slot, plan.maps[i].format, r->files), &bound) ||
                        std::string(bound.begin(), bound.end()) != rm.key) {
                        *note = "no build of these inputs made its " + rm.what + " map from what the record names";
                        return nullptr;
                    }
                    MaterialMap map;
                    if (!chain_from_cache(rm.key, rm.width, rm.height, rm.format, opt.cache, &map.chain)) {
                        *note = "the texture cache no longer holds its " + rm.what + " map";
                        return nullptr;
                    }
                    map.slot = plan.maps[i].slot;
                    map.what = plan.maps[i].what;  // the plan's own, not the record's
                    got.push_back(std::move(map));
                }
                *maps = std::move(got);
                return r;
            } catch (...) {
                note->clear();  // nothing allocated on this path: the failure may be the allocator's (the note is then left out)
                return nullptr;
            }
        };
        for (const MaterialBlock& b : material_blocks) {
            MaterialBuilt m;
            std::string field, why, note;
            if (is_surface(b.def)) {
                // A transparent surface: effect Grid, numbers only, no textures, nothing carried or recorded. A shader that is off (mods' shaders turned
                // off), missing, unreadable, outside the mod's folder, not SPIR-V or failing its checks leaves the material with the stock pattern in its
                // tint, with a warning, as a particle falls back to Kiln's sprite (the owner's choice, 2026-12-20: "use the tinted grid and warn"). A path
                // outside the mod's folder is never read. Whether the linked hooks run is kiln.ui's to find out when the game creates the pass (the row
                // vfx.surface_transparent); until then, and wherever it can't, the pass draws the stock pattern.
                say("material", b.def.name);
                const std::string at = b.def.where + ".shader: " + b.def.shader + ": ";
                Bytes code;
                if (!opt.skip_surfaces.empty()) {
                    diag.errors.push_back(b.def.where + ": transparent materials are off this start (" + opt.skip_surfaces + ")");
                    continue;
                }
                std::string hook_why;
                HookLinkInfo hook_info;
                const auto spirv = [](const Bytes& c) {
                    uint32_t magic = 0;
                    if (c.size() >= 4) std::memcpy(&magic, c.data(), 4);
                    return c.size() >= 20 && c.size() % 4 == 0 && magic == 0x07230203u;
                };
                if (opt.skip_shaders) hook_why = "mods' own shaders are off (kiln/config/vfx.json \"shaders\": false)";
                else if (opt.skip_shader_mods.count(mod.id)) hook_why = "this mod's shaders are off (kiln/config/vfx.json \"skipShaderMods\")";
                else if (!safe_rel(b.def.shader)) hook_why = "must be relative, inside the mod's folder (not read)";
                else if (!read_mod_module(mod.dir + "/" + b.def.shader, &code, &why)) hook_why = "can't read it (" + why + ")";
                else if (!spirv(code)) hook_why = "not SPIR-V (a compiled surface hook)";
                else hook_why = check_surface_hook(code.data(), code.size(), &hook_info);
                if (!hook_why.empty()) {
                    diag.warnings.push_back(at + hook_why + ": the material draws the game's grid in its tint instead");
                } else {
                    diag.notes.push_back(mod.id + ": " + b.def.shader + ": surface hook verified (" + std::to_string(hook_info.cost) + " instructions" +
                                         (hook_info.loop_cap ? ", loops capped at " + std::to_string(hook_info.loop_cap) + " passes" : "") + ")");
                    SurfaceCase c;
                    std::copy(b.def.tint, b.def.tint + 3, c.tint);
                    std::copy_n(b.def.shader_constants.begin(), std::min<size_t>(b.def.shader_constants.size(), kSurfaceMaxConstants), c.constants);
                    c.hook = std::move(code);
                    c.owner = mod.id + ": material " + b.def.name;
                    m.surface = std::move(c);
                }
                const uint32_t known = opt.known_surface_tag ? opt.known_surface_tag(mod.id, b.def.name, b.definition) : 0;
                const uint32_t tag = known ? known : next_surface_tag;
                if (!build_surface_material(b.def, mod.id, tag, &m.built, &why)) {
                    diag.errors.push_back(b.def.where + ": " + why);
                    continue;
                }
                if (!known) ++next_surface_tag;
                ++need.grid_materials;
                m.info.mod = mod.id;
                m.info.name = b.def.name;
                m.info.guid = m.built.guid;
                m.info.definition = b.definition;
                m.info.effect = kEffectGrid;
                m.info.tag = tag;
                m.info.shader = b.def.shader;
                m.info.constants = b.def.shader_constants;
                const Bytes block = grid_block(b.def, m.info.tag);
                for (uint32_t w = 0; w < kGridWords; ++w) std::memcpy(&m.info.record[w], block.data() + 4 * w, 4);
                if (m.surface) {
                    m.surface->tag = tag;
                    std::copy(m.info.record.begin(), m.info.record.end(), m.surface->record);
                }
                built_materials.push_back(std::move(m));
                continue;
            }
            const MaterialRecord* from_cache = opt.known_material ? nullptr : carried(b, &m.maps, &note);
            if (!from_cache && opt.carried_material && !note.empty()) try {  // a note for the debug log: losing it costs nothing else
                out.carry_notes.push_back(mod.id + ": material " + b.def.name + ": " + note);
            } catch (...) {
            }
            say(from_cache ? "material as the last start built it:" : "material", b.def.name);
            if (from_cache) {
                if (!build_material(b.def, mod.id, m.maps, &m.built, &why)) {
                    diag.errors.push_back(b.def.where + ": " + why);
                    continue;
                }
                ++out.materials_carried;
                for (const MaterialMap& map : m.maps) m.reused_chains.push_back(content_hash(map.chain.data.data(), map.chain.data.size()));
                if (opt.record_material) try {  // a record is a hint for later: losing it (out of memory) costs only that
                    MaterialRecord rec = *from_cache;
                    rec.guid = m.built.guid;
                    rec.render_flags = m.built.render_flags;
                    rec.block_flags = m.built.block_flags;
                    rec.textures = static_cast<uint32_t>(m.maps.size());
                    rec.chains = m.reused_chains;
                    rec.definition = b.definition;  // the index keeps the text; define_json's records go by this hash
                    opt.record_material(rec);       // its files and maps as carried
                } catch (...) {
                }
            } else if (const MaterialRecord* r = reusable(b)) {
                // the same definition and the same file bytes as a build already done: what material_maps and build_material gave then
                m.reused = true;
                m.built.guid = r->guid;
                m.built.render_flags = r->render_flags;
                m.built.block_flags = r->block_flags;
                m.reused_chains = r->chains;
                ++out.materials_reused;
            } else {
                std::vector<std::string> files;
                reading = opt.record_material ? &files : nullptr;
                const bool maps_ok = material_maps(b.def, load_image, opt.cache, &m.maps, &field, &why);
                reading = nullptr;
                if (!maps_ok) {
                    diag.errors.push_back(b.def.where + "." + field + ": " + why);
                    continue;
                }
                if (!build_material(b.def, mod.id, m.maps, &m.built, &why)) {
                    diag.errors.push_back(b.def.where + ": " + why);
                    continue;
                }
                ++out.materials_built;
                for (const MaterialMap& map : m.maps) m.reused_chains.push_back(content_hash(map.chain.data.data(), map.chain.data.size()));
                if (opt.record_material) try {
                    MaterialRecord rec;
                    rec.mod = mod.id;
                    rec.name = b.def.name;
                    rec.definition = b.definition;
                    for (const std::string& rel : files)
                        if (std::none_of(rec.files.begin(), rec.files.end(), [&](const auto& f) { return f.first == rel; })) rec.files.emplace_back(rel, file_hash.at(rel));
                    rec.guid = m.built.guid;
                    rec.render_flags = m.built.render_flags;
                    rec.block_flags = m.built.block_flags;
                    rec.textures = static_cast<uint32_t>(m.maps.size());
                    rec.chains = m.reused_chains;
                    rec.definition_text = b.definition_text;
                    for (const MaterialMap& map : m.maps)
                        rec.maps.push_back({map.slot, map.what, map.chain.width, map.chain.height, map.chain.format, map.chain.cache_key});
                    // the binding of this build's inputs to each chain, beside the chains (see bind_key): what a later start's carry checks
                    if (opt.cache.put)
                        for (size_t i = 0; i < m.maps.size(); ++i)
                            if (!m.maps[i].chain.cache_key.empty()) {
                                const std::string& key = m.maps[i].chain.cache_key;
                                opt.cache.put(bind_key(b.definition_text, i, m.maps[i].slot, m.maps[i].chain.format, rec.files), Bytes(key.begin(), key.end()));
                            }
                    opt.record_material(rec);
                } catch (...) {
                }
            }
            if (!b.def.replaces) ++need.materials;  // a replacement takes the game material's own slot
            for (const ContentHash& chain : m.reused_chains) need.streamed_textures.insert(content_hash_text(chain));
            m.info.mod = mod.id;
            m.info.name = b.def.name;
            m.info.guid = m.built.guid;
            m.info.render_flags = m.built.render_flags;
            m.info.block_flags = m.built.block_flags;
            m.info.textures = m.reused ? static_cast<uint32_t>(m.reused_chains.size()) : static_cast<uint32_t>(m.maps.size());
            m.info.definition = b.definition;
            m.info.replaces = b.def.replaces.has_value();
            built_materials.push_back(std::move(m));
        }
        if (built_vfx.empty() && built_materials.empty()) {
            finish();
            continue;
        }
        for (const std::string& name : used_meshes) {
            const BuiltMesh& m = meshes.at(name);
            if (!counted_meshes.count(m.guid)) need.mesh_bytes += m.blob.size();
        }
        std::string over;
        std::vector<std::string> budget_warns;
        if (!budget.try_add(need, &over, &budget_warns)) {
            refuse_mod(mod.id, mod.id + ": over the game's limits, none of its " + std::to_string(built_vfx.size()) + " VFX and " + std::to_string(built_materials.size()) +
                                       " material(s) are registered (" + over + ")");
            finish();
            continue;
        }
        for (const std::string& w : budget_warns) diag.warnings.push_back(mod.id + ": " + w);
        for (const std::string& name : used_meshes) counted_meshes.insert(meshes.at(name).guid);

        // Yes: serve it, blobs before the resources that name them.
        for (MaterialBuilt& m : built_materials) {
            for (const MaterialMap& map : m.maps) {
                const ContentHash chain = content_hash(map.chain.data.data(), map.chain.data.size());
                add_blob(out, shared, chain, map.chain.data.data(), map.chain.data.size(), mod.id + " material " + m.info.name + " " + map.what);
                const size_t tail_size = map.chain.data.size() - map.chain.tail_start;
                const uint8_t* tail = map.chain.data.data() + map.chain.tail_start;
                add_blob(out, shared, content_hash(tail, tail_size), tail, tail_size, mod.id + " material " + m.info.name + " " + map.what + " mip tail");
            }
            if (m.info.replaces && shared.resources.count(m.built.guid))
                diag.warnings.push_back(mod.id + ": material " + m.info.name + ": another mod earlier in the load order replaces " + guid_text(m.built.guid) +
                                        " already: that one draws (this one stands by, and draws if that mod unloads)");
            if (m.reused) shared.resources.insert(m.built.guid);  // nothing to serve: the build it was taken from served it
            else add_resource(out, shared, m.built.guid, kTypeMaterial, std::move(m.built.resource), mod.id + " material " + m.info.name, m.info.replaces, mod.id);
            if (m.surface) {
                surface_cases.push_back(std::move(*m.surface));
                surface_case_of.push_back(out.materials.size());
            }
            out.materials.push_back(std::move(m.info));
        }
        if (built_vfx.empty()) {
            finish();
            continue;
        }
        if (!shared.modules) {
            shared.modules = true;
            for (Module m : {Module::Emitter, Module::Sprite, Module::Light}) {
                const ModuleInfo info = opt.modules ? opt.modules->starter(m) : starter_module(m);
                add_blob(out, shared, info.hash, info.data, info.size, info.name);
            }
        }
        if (uses_model_module && !shared.model_module) {
            shared.model_module = true;
            const ModuleInfo info = opt.modules ? opt.modules->starter(Module::Model) : starter_module(Module::Model);
            add_blob(out, shared, info.hash, info.data, info.size, info.name);
        }
        if (uses_decal_module && !shared.decal_module) {
            shared.decal_module = true;
            const ModuleInfo info = opt.modules ? opt.modules->starter(Module::Decal) : starter_module(Module::Decal);
            add_blob(out, shared, info.hash, info.data, info.size, info.name);
        }
        if (uses_grass_module && !shared.grass_module) {
            shared.grass_module = true;
            const ModuleInfo info = opt.modules ? opt.modules->starter(Module::DecalGrass) : starter_module(Module::DecalGrass);
            add_blob(out, shared, info.hash, info.data, info.size, info.name);
        }
        for (DecalBuilt& d : built_decals) {
            for (const MaterialMap& map : d.maps) {
                add_blob(out, shared, content_hash(map.chain.data.data(), map.chain.data.size()), map.chain.data.data(), map.chain.data.size(), d.what + " " + map.what);
                const size_t tail_size = map.chain.data.size() - map.chain.tail_start;
                const uint8_t* tail = map.chain.data.data() + map.chain.tail_start;
                add_blob(out, shared, content_hash(tail, tail_size), tail, tail_size, d.what + " " + map.what + " mip tail");
            }
            add_resource(out, shared, d.built.guid, kTypeDecal, std::move(d.built.resource), d.what, false, mod.id);
        }
        for (const auto& [path, code] : mod_modules) {
            add_blob(out, shared, content_hash(code.data(), code.size()), code.data(), code.size(), mod.id + " particle shader " + path);
            ++out.mod_modules;
        }
        for (const std::string& name : used_meshes) {
            const BuiltMesh& m = meshes.at(name);
            add_blob(out, shared, m.hash, m.blob.data(), m.blob.size(), "kiln mesh " + name);
            add_resource(out, shared, m.guid, kTypeMesh, m.resource, "kiln mesh " + name);
        }
        for (auto& [key, t] : textures) {
            add_blob(out, shared, t.hash, t.blob.data(), t.blob.size(), mod.id + " texture " + key);
            add_resource(out, shared, t.guid, kTypeTexture, std::move(t.resource), mod.id + " texture " + key);
            out.effect_textures.push_back({mod.name.empty() ? mod.id : mod.name, guid_text(t.guid), t.width, t.height, t.levels, t.ranges, 16});
        }
        for (size_t i = 0; i < built_vfx.size(); ++i) {
            const Bytes& resource = built_vfx[i].second;
            out.effect_data.push_back({mod.name.empty() ? mod.id : mod.name, guid_text(built_vfx[i].first),
                                       kvx::datastore::data_bytes(resource.data(), resource.size())});
            add_resource(out, shared, built_vfx[i].first, kTypeVfx, std::move(built_vfx[i].second), vfx_names[i], false, mod.id);
        }
        for (BuiltBlock& b : built_blocks) out.blocks.push_back(std::move(b));
        finish();
    }
    // Every served transparent material whose hook passed, in one surface module. A failure here (hooks that pass alone but not together, the
    // module's size) leaves them all with the stock pattern in their tints, and says why.
    if (!surface_cases.empty()) {
        if (std::string why = link_surface_module(surface_cases, &out.surface_module, &out.surface); !why.empty()) {
            out.warnings.push_back("transparent materials' hooks: " + why + ": every transparent material draws the game's grid in its tint instead");
            out.surface_module.clear();
            out.surface = SurfaceLinkInfo{};
        } else {
            for (size_t k = 0; k < surface_case_of.size(); ++k) {
                BuiltMaterialBlock& m = out.materials[surface_case_of[k]];
                m.hook = true;
                m.hook_hash = content_hash(surface_cases[k].hook.data(), surface_cases[k].hook.size());
            }
        }
    }
    out.used_vfx = budget.used_vfx();
    out.used_meshes = budget.used_meshes();
    out.used_sounds = budget.used_sounds();
    out.used_curves = budget.used_curves();
    out.used_mesh_bytes = budget.used_mesh_bytes();
    out.used_materials = budget.used_materials();
    out.used_streamed_textures = budget.used_streamed_textures();
    out.used_grid_materials = budget.used_grid_materials();
    out.used_decals = budget.used_decals();
    return out;
}

ojson report_json(const CookResult& r) {
    ojson j = ojson::object();
    j["ok"] = r.errors.empty() && r.refused_mods.empty();
    ojson blocks = ojson::array();
    for (const BuiltBlock& b : r.blocks) {
        ojson o = ojson::object();
        o["mod"] = b.mod;
        o["name"] = b.name;
        o["guid"] = guid_text(b.guid);
        o["entries"] = b.entries;
        o["emitters"] = b.emitters;
        o["killTime"] = b.kill_time;
        o["loops"] = b.loops;
        if (b.decals) o["decals"] = b.decals;
        if (b.stop_after >= 0) o["stopAfterSeconds"] = b.stop_after;
        blocks.push_back(std::move(o));
    }
    j["blocks"] = std::move(blocks);
    ojson materials = ojson::array();
    for (const BuiltMaterialBlock& m : r.materials) {
        ojson o = ojson::object();
        o["mod"] = m.mod;
        o["name"] = m.name;
        o["guid"] = guid_text(m.guid);
        o["renderFlags"] = m.render_flags;
        o["blockFlags"] = m.block_flags;
        o["textures"] = m.textures;
        o["pipelines"] = material_pipelines(m.render_flags, m.effect);
        if (m.replaces) o["replaces"] = true;
        if (m.effect == kEffectGrid) {
            o["effect"] = "Grid";
            o["tag"] = m.tag;
            o["shader"] = m.shader;
            o["shaderConstants"] = m.constants;
            ojson words = ojson::array();
            for (uint32_t w : m.record) words.push_back(w);
            o["record"] = std::move(words);
            o["hook"] = m.hook;  // linked into surfaceModule; false: the stock grid in its tint
        }
        materials.push_back(std::move(o));
    }
    j["materials"] = std::move(materials);
    if (!r.surface_module.empty()) {
        ojson hooks = ojson::array();
        for (const HookLinkInfo& h : r.surface.per_hook)
            hooks.push_back({{"abi", h.abi}, {"instructions", h.instructions}, {"cost", h.cost}, {"loops", h.loops}, {"loopCap", h.loop_cap}, {"clampedIndices", h.clamped}});
        j["surfaceModule"] = {{"bytes", r.surface_module.size()},
                              {"hash", content_hash_text(content_hash(r.surface_module.data(), r.surface_module.size()))},
                              {"cases", r.surface.cases},
                              {"hooks", std::move(hooks)}};
    }
    j["errors"] = r.errors;
    j["warnings"] = r.warnings;
    j["notes"] = r.notes;
    j["refusedMods"] = r.refused_mods;
    j["modModules"] = r.mod_modules;
    ojson b = ojson::object();
    b["vfx"] = {{"game", r.game.vfx}, {"mods", r.used_vfx}, {"capacity", r.capacity.vfx}};
    b["meshes"] = {{"game", r.game.meshes}, {"mods", r.used_meshes}, {"capacity", r.capacity.meshes}};
    b["meshBytes"] = {{"game", r.game.mesh_bytes}, {"mods", r.used_mesh_bytes}, {"capacity", r.capacity.mesh_bytes}, {"margin", r.capacity.mesh_margin}};
    b["sounds"] = {{"game", r.game.sounds}, {"mods", r.used_sounds}, {"capacity", r.capacity.sounds}};
    b["curves"] = {{"game", r.game.curves}, {"mods", r.used_curves}, {"capacity", r.capacity.curves}};
    b["materials"] = {{"game", r.game.materials}, {"mods", r.used_materials}, {"capacity", r.capacity.materials}};
    // roomKnown false: the game's building grid takes records from the same pool while a world runs, how many was not measured
    b["gridMaterials"] = {{"game", r.game.grid_materials}, {"mods", r.used_grid_materials}, {"capacity", r.capacity.grid_materials}, {"roomKnown", Budget::grid_room_known}};
    b["streamedTextures"] = {{"game", r.game.streamed_textures}, {"mods", r.used_streamed_textures}, {"capacity", r.capacity.streamed_textures}};
    b["decalMaterials"] = {{"game", r.game.decals}, {"mods", r.used_decals}, {"capacity", r.capacity.decals}};
    // What the effects' textures take in the game's texture pool at full size, which Kiln enlarges by this much (and a reserve)
    // as far as the graphics memory allows.
    uint64_t texture_bytes = 0;
    for (const auto& t : r.effect_textures) texture_bytes += kvx::texpool::texture_bytes(t, 0);
    b["effectTextures"] = {{"mods", texture_bytes}, {"textures", r.effect_textures.size()}};
    // What the mods' effects take in the game's effect data store, which Kiln enlarges by this much (and a reserve).
    uint64_t data_bytes = 0;
    for (const auto& e : r.effect_data) data_bytes += e.bytes;
    b["effectData"] = {{"mods", data_bytes}, {"effects", r.effect_data.size()}};
    j["budget"] = std::move(b);
    return j;
}

}  // namespace kvb
