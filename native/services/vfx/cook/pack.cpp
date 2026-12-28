// SPDX-License-Identifier: MIT
// A set of mods -> everything to serve. One mod's mistakes stay its own: a wrong block is dropped by name, a mod over the budget is refused
// whole and says which limit, and none of it can reach the game's fatal paths.
#include <algorithm>
#include <cctype>
#include <deque>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <tuple>

#include "../shaders/kiln_vfx_params.h"
#include "prepare.h"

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

// A file's size and write time (0, 0: it can't be told).
std::pair<uint64_t, int64_t> file_stamp(const std::string& path) {
    std::error_code no_size, no_time;
    const fs::path p = to_path(path);
    const uint64_t size = fs::file_size(p, no_size);
    const auto time = fs::last_write_time(p, no_time);
    if (no_size || no_time) return {0, 0};
    return {size, static_cast<int64_t>(time.time_since_epoch().count())};
}

// The file is as it was recorded: the same size and write time (as lookup.h keeps a mod's materials), else the same bytes.
template <class Read>
bool same_file(const std::string& path, const FileRecord& r, Read&& read_bytes) {
    const auto [size, time] = file_stamp(path);
    if (time && size == r.size && time == r.time) return true;
    Bytes now;
    return read_bytes(&now) && content_hash(now.data(), now.size()) == r.file;
}

struct Block {
    VfxDef def;
    uint64_t definition = 0;
};

// One mod as parsed (all mods are, before anything is built: their materials are built together).
struct ModWork {
    const ModInput* mod = nullptr;
    size_t nth = 0;
    bool twice = false;  // listed twice: ignored
    Diagnostics diag;
    std::vector<Block> blocks;
    std::vector<MaterialBlock> material_blocks;
    size_t first_material = 0;  // where its materials are among all that are built
};

// A manifest rule (lint KL208 says it first): a new VFX or material has to be on every client that may see it.
bool server_only(const ModInput& mod) { return mod.side == "server"; }
bool missing_clients(const ModInput& mod) { return mod.side != "client" && mod.clients != "mod"; }

struct Shared {
    std::set<std::string> blobs;  // content hash text
    std::set<Guid> resources;
    bool modules = false;
    bool model_module = false;  // kiln_model: served with the first VFX that has a model particle, never for quads alone
};

void add_blob(CookResult& r, Shared& sh, const ContentHash& h, const uint8_t* data, size_t size, const std::string& what,
              const std::string& mod = {}) {
    if (!sh.blobs.insert(content_hash_text(h)).second) return;
    r.blobs.push_back({h, Bytes(data, data + size), what, mod});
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
    for (Module m : {Module::Emitter, Module::Sprite, Module::Light, Module::Model}) {
        const ModuleInfo info = opt.modules ? opt.modules->starter(m) : starter_module(m);
        const std::string bad = check_module(info.data, info.size);
        if (!bad.empty()) {
            out.errors.push_back(std::string("starter module ") + info.name + ": " + bad + ": no Kiln VFX this session");
            return out;
        }
    }

    Shared shared;
    std::map<std::string, BuiltMesh> meshes;  // built-ins used so far
    std::set<std::string> seen_mods;
    std::set<Guid> counted_meshes;

    std::deque<ModWork> parsed;
    for (const ModInput& mod : mods) {
        ModWork& w = parsed.emplace_back();
        w.mod = &mod;
        w.nth = parsed.size();
        if (!seen_mods.insert(mod.id).second) {
            w.twice = true;
            continue;
        }
        Diagnostics& diag = w.diag;
        std::vector<Block>& blocks = w.blocks;
        std::set<std::string> names;
        std::set<Guid> ids;
        std::vector<MaterialBlock>& material_blocks = w.material_blocks;
        std::set<Guid> material_ids;
        for (const auto& [file, text] : mod.documents) {
            const ojson doc = parse_relaxed(text);
            if (doc.is_discarded() || !doc.is_object()) {
                diag.errors.push_back(mod.id + ": " + file + ": not valid JSON");
                continue;
            }
            const auto mat = doc.find("materials");
            if (mat != doc.end() && !opt.skip_materials) {
                const auto mfmt = doc.find("format");
                if (mfmt != doc.end() && (!mfmt->is_number_integer() || mfmt->get<int>() != 1)) {
                    diag.errors.push_back(mod.id + ": " + file + ": format " + mfmt->dump() + ": this Kiln reads format 1");
                } else if (!mat->is_object()) {
                    diag.errors.push_back(mod.id + ": " + file + ": materials: expected an object of blocks by name");
                } else {
                    for (auto it = mat->begin(); it != mat->end(); ++it) {
                        const std::string where = mod.id + ": " + file + ": materials." + it.key();
                        MaterialBlock b;
                        if (!parse_material(it.value(), it.key(), where, &b.def, &diag)) continue;
                        if (b.def.replaces && opt.game_has_material && !opt.game_has_material(*b.def.replaces)) {
                            diag.errors.push_back(where + (b.def.edits ? ".edits" : ".replaces") + ": not a material of this game build (mod-defined materials cannot be replaced)");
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
                        b.definition_text = it.value().dump();
                        b.definition = fnv64(b.definition_text);
                        material_blocks.push_back(std::move(b));
                    }
                }
            }
            const auto sec = doc.find("vfx");
            if (sec == doc.end() || opt.skip_vfx) continue;
            const auto fmt = doc.find("format");
            if (fmt != doc.end() && (!fmt->is_number_integer() || fmt->get<int>() != 1)) {
                diag.errors.push_back(mod.id + ": " + file + ": format " + fmt->dump() + ": this Kiln reads format 1");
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
    }

    // Every material that will be built, checked and built here, on several threads; the loop below takes them in this order.
    std::vector<MaterialWork> work;
    for (ModWork& w : parsed) {
        if (w.twice || server_only(*w.mod) || missing_clients(*w.mod)) continue;
        w.first_material = work.size();
        for (const MaterialBlock& b : w.material_blocks) work.push_back({w.mod, w.nth, &b});
    }
    std::vector<PreparedMaterial> prepared = prepare_materials(work, mods.size(), opt, read);

    for (ModWork& w : parsed) {
        const ModInput& mod = *w.mod;
        if (w.twice) {
            out.warnings.push_back("mod " + mod.id + ": listed twice, the second is ignored");
            continue;
        }
        Diagnostics& diag = w.diag;
        std::vector<Block>& blocks = w.blocks;
        const std::vector<MaterialBlock>& material_blocks = w.material_blocks;
        std::map<std::string, const MaterialDef*> material_named;
        for (const MaterialBlock& m : material_blocks) material_named[m.def.name] = &m.def;
        // Materials that aren't built here but that a particle may name: what a definition from code came without, or all of them when new materials are off.
        // What is wrong in them is said where they are built.
        std::deque<MaterialDef> looked_up;
        if (!blocks.empty()) {
            Diagnostics ignored;
            const auto look_in = [&](const std::string& text) {
                const ojson doc = parse_relaxed(text);
                if (doc.is_discarded() || !doc.is_object() || !doc.contains("materials") || !doc["materials"].is_object()) return;
                for (auto it = doc["materials"].begin(); it != doc["materials"].end(); ++it) {
                    MaterialDef def;
                    if (!material_named.count(it.key()) && parse_material(it.value(), it.key(), "", &def, &ignored)) {
                        looked_up.push_back(std::move(def));
                        material_named[it.key()] = &looked_up.back();
                    }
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
        if (server_only(mod)) {
            diag.warnings.push_back(mod.id + ": side \"server\": clients never load this mod, so its " + std::to_string(blocks.size()) + " VFX block(s) and " + std::to_string(material_blocks.size()) + " material(s) are skipped");
            finish();
            continue;
        }
        if (missing_clients(mod)) {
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
        std::map<std::string, Bytes> mod_modules;            // by path, those that passed and were linked here
        std::map<std::string, ContentHash> linked_hashes;    // by path, all that passed: those linked here and the recorded ones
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
                if (why.empty() && !linked_hashes.count(p.shader)) {
                    Bytes code;
                    Bytes linked;
                    ModModuleInfo info;
                    const std::string path = mod.dir + "/" + p.shader;
                    const std::string record_key = "shader\n" + mod.id + "\n" + path + "\n" + std::to_string(opt.modules ? opt.modules->layout : 0);
                    const auto stamp = opt.record_files ? file_stamp(path) : std::pair<uint64_t, int64_t>{};  // before the read
                    FileRecord known;
                    if (opt.known_files && opt.known_files->get(record_key, &known) && same_file(path, known, [&](Bytes* bytes) {
                            std::string ignored;
                            return read_mod_module(path, bytes, &ignored);
                        })) {
                        diag.notes.push_back(known.note);
                        linked_hashes[p.shader] = known.module;
                        ++out.shaders_reused;
                    } else if (!read_mod_module(path, &code, &why)) why = "can't read it (" + why + ")";
                    else if (std::string bad = check_mod_module(code.data(), code.size(), &info, &linked); !bad.empty()) why = bad;
                    else if (std::string moved; opt.modules && !opt.modules->apply(&linked, &moved))
                        why = "Kiln's sprite could not be placed on this game's binding layout (" + moved + ")";
                    else {
                        // What the game compiles is Kiln's sprite with the verified hooks linked in, never the mod's bytes.
                        std::string hooks;
                        for (const std::string& h : info.hooks) hooks += (hooks.empty() ? "" : ", ") + h;
                        diag.notes.push_back(mod.id + ": " + p.shader + ": hooks " + hooks + " linked into Kiln's sprite (" + std::to_string(info.cost) +
                                             " instructions" + (info.loop_cap ? ", loops capped at " + std::to_string(info.loop_cap) + " passes" : "") + ")");
                        ++out.shaders_linked;
                        linked_hashes[p.shader] = content_hash(linked.data(), linked.size());
                        if (opt.record_files) {
                            FileRecord record;
                            std::tie(record.size, record.time) = stamp;
                            record.file = content_hash(code.data(), code.size());
                            record.module = linked_hashes[p.shader];
                            record.note = diag.notes.back();
                            opt.record_files->put(record_key, std::move(record));
                        }
                        mod_modules[p.shader] = std::move(linked);
                    }
                }
                if (!why.empty()) {
                    diag.warnings.push_back(at + why + ": Kiln's own sprite draws this particle instead");
                    continue;
                }
                p.shader_hash = linked_hashes.at(p.shader);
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

        // Textures, meshes and the VFX of this mod, kept aside until the budget says yes.
        std::map<std::string, BuiltTexture> textures;
        std::vector<BuiltBlock> built_blocks;
        std::vector<std::pair<Guid, Bytes>> built_vfx;
        std::vector<std::string> vfx_names;
        BudgetNeed need;
        std::vector<std::string> used_meshes, used_textures;
        bool uses_model_module = false;
        size_t built_n = 0;
        for (Block& b : blocks) {
            if (opt.progress) opt.progress(mod.id, w.nth, mods.size(), "VFX", b.def.name, built_n, blocks.size());
            ++built_n;
            bool bad = false;
            // It has said which material isn't there.
            if (std::any_of(b.def.particles.begin(), b.def.particles.end(), [&](const ParticleDef& p) { return !p.material.empty() && !material_named.count(p.material); })) continue;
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
                const std::string record_key = "texture\n" + mod.id + "\n" + path + (p.texture_linear ? "\nlinear" : "");
                std::pair<uint64_t, int64_t> stamp{};
                FileRecord known;
                BuiltTexture t;  // one taken from a record has no resource and no blob
                bool reused = false;
                if (!safe_rel(p.texture)) why = "must be relative, inside the mod's folder";
                else if (opt.known_files && opt.known_files->get(record_key, &known) && same_file(path, known, [&](Bytes* bytes) {
                             std::string ignored;
                             return read(path, bytes, &ignored);
                         })) {
                    t.guid = known.guid;
                    t.width = known.width, t.height = known.height, t.levels = known.levels, t.ranges = known.ranges;
                    reused = true;
                    ++out.textures_reused;
                } else {
                    if (opt.record_files) stamp = file_stamp(path);  // before the read
                    if (!read(path, &png, &why)) why = "can't read it (" + why + ")";
                }
                if (why.empty() && !reused && build_texture(png, mod.id, p.texture, p.texture_linear, opt.cache, &t, &why)) {
                    ++out.textures_built;
                    if (opt.record_files) {
                        FileRecord record;
                        std::tie(record.size, record.time) = stamp;
                        record.file = content_hash(png.data(), png.size());
                        record.guid = t.guid;
                        record.width = t.width, record.height = t.height, record.levels = t.levels, record.ranges = t.ranges;
                        opt.record_files->put(record_key, std::move(record));
                    }
                }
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
            BuiltVfx v;
            std::string why;
            const auto mesh_of = [&](const ParticleDef& p) { return meshes.at(p.mesh).guid; };
            const auto tex_of = [&](const ParticleDef& p) { return textures.at(p.texture + (p.texture_linear ? "#linear" : "")).guid; };
            if (!build_vfx(b.def, mod.id, mesh_of, tex_of, &v, &why, opt.modules)) {
                diag.errors.push_back(b.def.where + ": " + why);
                continue;
            }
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
            info.stop_after = v.stop_after;
            info.loops = v.loops;
            info.definition = b.definition;
            built_blocks.push_back(info);
            built_vfx.emplace_back(v.guid, std::move(v.resource));
            uses_model_module |= std::any_of(b.def.particles.begin(), b.def.particles.end(), [](const ParticleDef& p) { return p.is_model(); });
            vfx_names.push_back(mod.id + ":" + b.def.name);
        }
        // Materials: built above, and nothing is kept until the budget says yes.
        struct MaterialBuilt {
            BuiltMaterial built;
            std::vector<MaterialMap> maps;
            BuiltMaterialBlock info;
            std::vector<ContentHash> reused_chains;  // taken from a MaterialRecord: no maps, these hashes
            bool reused = false;
        };
        std::vector<MaterialBuilt> built_materials;
        std::set<std::string> large;  // textures already warned about
        for (size_t n = 0; n < material_blocks.size(); ++n) {
            const MaterialBlock& b = material_blocks[n];
            PreparedMaterial& p = prepared[w.first_material + n];
            if (!p.carried && opt.carried_material && !p.note.empty()) try {  // a note for the debug log: losing it costs nothing else
                out.carry_notes.push_back(mod.id + ": material " + b.def.name + ": " + p.note);
            } catch (...) {
            }
            for (const LoadedImage& image : p.loaded)
                if (std::max(image.w, image.h) > kMaxMaterialTextureSide && large.insert(image.rel).second)
                    diag.warnings.push_back(mod.id + ": " + image.rel + " is " + std::to_string(image.w) + "x" + std::to_string(image.h) + " (above " +
                                            std::to_string(kMaxMaterialTextureSide) + ": heavy on memory and cook time; using it anyway)");
            if (!p.error.empty()) {
                diag.errors.push_back(p.error);
                continue;
            }
            MaterialBuilt m;
            m.built = std::move(p.built);
            m.maps = std::move(p.maps);
            m.reused_chains = std::move(p.chains);
            m.reused = p.reused;
            ++(p.carried ? out.materials_carried : p.reused ? out.materials_reused : out.materials_built);
            if (p.record) try {  // a record is a hint for later: losing it (out of memory) costs only that
                opt.record_material(*p.record);
            } catch (...) {
            }
            if (!b.def.tint_mask.empty() && !m.built.tint_bits)
                diag.warnings.push_back(b.def.where + ".tintMask: " + b.def.tint_mask +
                                        " has nothing painted in R, G or B (what is see-through doesn't count): the material takes no skin colour and no dye");
            if (!b.def.replaces) ++need.materials;  // a replacement takes the game material's own slot
            for (const ContentHash& chain : m.reused_chains) need.streamed_textures.insert(content_hash_text(chain));
            m.info.mod = mod.id;
            m.info.name = b.def.name;
            m.info.guid = m.built.guid;
            m.info.render_flags = m.built.render_flags;
            m.info.block_flags = m.built.block_flags;
            m.info.tint_bits = m.built.tint_bits;
            m.info.textures = m.reused ? static_cast<uint32_t>(m.reused_chains.size()) : static_cast<uint32_t>(m.maps.size());
            m.info.definition = b.definition;
            m.info.replaces = b.def.replaces.has_value();
            m.info.subsurface = b.def.scattering.has_value();
            m.info.edits = b.def.edits;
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
        std::string over, budget_warn;
        if (!budget.try_add(need, &over, &budget_warn)) {
            refuse_mod(mod.id, mod.id + ": over the game's limits, none of its " + std::to_string(built_vfx.size()) + " VFX and " + std::to_string(built_materials.size()) +
                                       " material(s) are registered (" + over + ")");
            finish();
            continue;
        }
        if (!budget_warn.empty())
            diag.warnings.push_back(mod.id + ": over the game's live material pool (" + budget_warn + ")");
        for (const std::string& name : used_meshes) counted_meshes.insert(meshes.at(name).guid);

        // Yes: serve it, blobs before the resources that name them.
        for (MaterialBuilt& m : built_materials) {
            for (const MaterialMap& map : m.maps) {
                const ContentHash chain = content_hash(map.chain.data.data(), map.chain.data.size());
                add_blob(out, shared, chain, map.chain.data.data(), map.chain.data.size(), mod.id + " material " + m.info.name + " " + map.what, mod.id);
                const size_t tail_size = map.chain.data.size() - map.chain.tail_start;
                const uint8_t* tail = map.chain.data.data() + map.chain.tail_start;
                add_blob(out, shared, content_hash(tail, tail_size), tail, tail_size, mod.id + " material " + m.info.name + " " + map.what + " mip tail", mod.id);
            }
            if (m.info.edits && (!m.info.subsurface || !opt.game_has_material)) {
                // Offline checks can verify the definition and maps, but must never export an incomplete resource.
                if (m.info.subsurface) diag.notes.push_back(mod.id + ": material " + m.info.name + ": edits is applied at game start only");
                out.materials.push_back(std::move(m.info));
                continue;
            }
            if (m.info.replaces && shared.resources.count(m.built.guid))
                diag.warnings.push_back(mod.id + ": material " + m.info.name + ": another mod earlier in the load order replaces " + guid_text(m.built.guid) +
                                        " already: that one draws (this one stands by, and draws if that mod unloads)");
            if (m.reused) shared.resources.insert(m.built.guid);  // nothing to serve: the build it was taken from served it
            else {
                add_resource(out, shared, m.built.guid, kTypeMaterial, std::move(m.built.resource), mod.id + " material " + m.info.name, m.info.replaces, mod.id);
                if (m.built.edit) out.resources.back().edit = std::move(m.built.edit);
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
        for (const auto& [path, code] : mod_modules) {
            add_blob(out, shared, content_hash(code.data(), code.size()), code.data(), code.size(), mod.id + " particle shader " + path, mod.id);
            ++out.mod_modules;
        }
        out.mod_modules += static_cast<uint32_t>(linked_hashes.size() - mod_modules.size());  // the recorded ones: the boot build serves them
        for (const std::string& name : used_meshes) {
            const BuiltMesh& m = meshes.at(name);
            add_blob(out, shared, m.hash, m.blob.data(), m.blob.size(), "kiln mesh " + name);
            add_resource(out, shared, m.guid, kTypeMesh, m.resource, "kiln mesh " + name);
        }
        for (auto& [key, t] : textures) {
            if (!t.resource.empty()) {  // empty: taken from a record, the boot build serves it
                add_blob(out, shared, t.hash, t.blob.data(), t.blob.size(), mod.id + " texture " + key, mod.id);
                add_resource(out, shared, t.guid, kTypeTexture, std::move(t.resource), mod.id + " texture " + key);
            }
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
    out.used_vfx = budget.used_vfx();
    out.used_meshes = budget.used_meshes();
    out.used_sounds = budget.used_sounds();
    out.used_curves = budget.used_curves();
    out.used_mesh_bytes = budget.used_mesh_bytes();
    out.used_materials = budget.used_materials();
    out.used_streamed_textures = budget.used_streamed_textures();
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
        if (m.tint_bits) {
            ojson channels = ojson::array();  // the colours it takes: 0, 1, 2
            for (uint32_t c = 0; c < 3; ++c)
                if (m.tint_bits >> c & 1) channels.push_back(c);
            o["tintChannels"] = std::move(channels);
        }
        o["pipelines"] = material_pipelines(m.render_flags);
        if (m.replaces) o["replaces"] = true;
        if (m.subsurface) o["subsurface"] = true;
        if (m.edits) o["edits"] = true;
        materials.push_back(std::move(o));
    }
    j["materials"] = std::move(materials);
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
    b["streamedTextures"] = {{"game", r.game.streamed_textures}, {"mods", r.used_streamed_textures}, {"capacity", r.capacity.streamed_textures}};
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
