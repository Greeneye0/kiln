// SPDX-License-Identifier: MIT
// prepare.h, in two passes over the threads. First each material: it is taken from an earlier start's record (the carry-over index), or
// from one of this process (define_json), else it asks for its maps. Then the maps, one task for each distinct recipe of a mod, so that
// textures that several materials share are read, decoded and encoded once; the last map of a material hands on the task that puts it
// together. All of it gives what building one material after the other gives: the maps depend only on their recipe and the files' bytes.
#include <algorithm>
#include <cstring>
#include <map>
#include <memory>
#include <new>

#include "prepare.h"
#include "tasks.h"

namespace kvb {
namespace {

// What the maps being made may hold of decoded pixels at once (a 4096x4096 texture is 64 MiB; a map's copies and mips come on top).
constexpr size_t kPixelBytes = size_t{512} << 20;
constexpr std::chrono::milliseconds kTick{1000};

// The cache name under which a full build binds one of a material's maps to the chain it made: from everything that makes that map's pixels
// (the encoder, the code that makes maps, the definition text, the map's place, slot and format, and every input file of the material with
// the hash of its bytes, in material_plan's order). A carry looks it up from this start's definition and this start's hashes of the files,
// so a record of the index cannot point a material at chains another input made; the entry is a cache entry like a chain (its own checksum,
// rebuilt when wrong). Maps code 1 is not named, so that the bindings of Kiln 0.2.0-dev.33.30 and older are still found.
std::string bind_key(const std::string& definition, size_t index, uint32_t slot, uint8_t format, const std::vector<std::pair<std::string, ContentHash>>& files) {
    std::string s = std::string("kiln-vfx material map\n") + kEncoderVersion + "\n";
    if constexpr (kMapsVersion != 1) s += "maps " + std::to_string(kMapsVersion) + "\n";
    s += definition + "\n" + std::to_string(index) + " " + std::to_string(slot) + " " + std::to_string(format) + "\n";
    for (const auto& [rel, hash] : files) s += rel + '\0' + content_hash_text(hash) + "\n";
    return "bind-" + content_hash_text(content_hash(s.data(), s.size()));
}

// One distinct map of a mod: made once, for every material that has it.
struct MapJob {
    MapRecipe recipe;
    const std::string* dir = nullptr;  // the mod's folder
    // made by the job
    MaterialMap map;
    ContentHash chain;
    struct File {
        LoadedImage image;
        ContentHash bytes;  // the file's, for a record (not set without record_material)
    };
    std::vector<File> read;  // what was decoded, in order
    bool failed = false;
    int failed_file = 0;  // which of recipe.file
    std::string why;
    // under the graph's lock
    bool queued = false;
    size_t users = 0;              // the materials that have not taken it yet (all are counted before it is made)
    std::vector<size_t> waiting;   // those that wait for it
};

struct Graph {
    std::mutex mu;
    std::map<std::string, std::unique_ptr<MapJob>> jobs;  // by the mod's folder and the recipe's key
};

struct Item {
    std::vector<MapRecipe> recipes;
    std::vector<MapJob*> jobs;  // of the recipes, in their order
    size_t waits = 0;           // under the graph's lock: the jobs not done yet
};

class Prepare {
public:
    Prepare(const std::vector<MaterialWork>& work, size_t mods, const CookOptions& opt, const ReadFile& read, unsigned threads, size_t pixel_bytes)
        : work_(work), mods_(mods), opt_(opt), read_(read), out_(work.size()), items_(work.size()), tasks_(threads), pixels_(pixel_bytes, tasks_.spare()) {}

    std::vector<PreparedMaterial> run() {
        std::function<void()> tick;
        if (opt_.progress) tick = [this] { say("material", nullptr, work_[last_.load()]); };
        for (size_t i = 0; i < work_.size(); ++i) tasks_.add([this, i] { check(i); });
        tasks_.run(kTick, tick);
        for (size_t i = 0; i < work_.size(); ++i)  // in the order of the materials, so they finish in about that order
            for (MapJob* job : items_[i].jobs)
                if (!job->queued) {
                    job->queued = true;
                    tasks_.add([this, job, i] { make(*job, i); });
                }
        tasks_.run(kTick, tick);
        return std::move(out_);
    }

private:
    void say(const char* kind, const std::string* name, const MaterialWork& w) {
        if (!opt_.progress) return;
        static const std::string none;
        std::lock_guard lk(callbacks_);
        opt_.progress(w.mod->id, w.nth, mods_, kind, name ? *name : none, finished_.load(), work_.size());
    }

    void finished(const MaterialWork& w) {
        ++finished_;
        say("material", &w.block->def.name, w);
    }

    // A material's first task: an earlier build of it, else the jobs of its maps.
    void check(size_t i) {
        const MaterialWork& w = work_[i];
        PreparedMaterial& out = out_[i];
        last_ = i;
        const MaterialRecord* from_cache = opt_.known_material ? nullptr : carried(w, &out.maps, &out.note);
        say(from_cache ? "material as the last start built it" : "material", &w.block->def.name, w);
        if (from_cache) {
            out.carried = true;
            take_carried(w, *from_cache, out);
            finished(w);
            return;
        }
        MaterialRecord known;
        if (reusable(w, &known)) {
            // the same definition and the same file bytes as a build already done: what material_maps and build_material gave then
            out.reused = true;
            out.built.guid = known.guid;
            out.built.render_flags = known.render_flags;
            out.built.block_flags = known.block_flags;
            out.built.tint_bits = known.tint_bits;
            out.chains = std::move(known.chains);
            finished(w);
            return;
        }
        Item& item = items_[i];
        item.recipes = material_recipes(w.block->def);
        if (item.recipes.empty()) return assemble(i);  // edits can use only the game's textures
        std::lock_guard lk(graph_.mu);
        for (const MapRecipe& r : item.recipes) {
            std::unique_ptr<MapJob>& slot = graph_.jobs[w.mod->dir + '\0' + r.key()];
            if (!slot) {
                slot = std::make_unique<MapJob>();
                slot->recipe = r;
                slot->dir = &w.mod->dir;
            }
            ++slot->users;
            item.jobs.push_back(slot.get());
            if (std::find(slot->waiting.begin(), slot->waiting.end(), i) == slot->waiting.end()) {
                slot->waiting.push_back(i);
                ++item.waits;
            }
        }
    }

    // One map: its files read (within the budget of pixels), decoded, turned into its pixels and encoded, or taken from the cache by them.
    void make(MapJob& job, size_t asked_by) {
        last_ = asked_by;
        const MapRecipe& r = job.recipe;
        struct Input {
            Bytes png;
            std::string why;  // why it could not be read; empty: read
        };
        Input inputs[2];
        size_t pixels = 0;
        uint32_t width = 0, height = 0;
        for (int k = 0; k < 2; ++k) {
            if (r.file[k].empty() || (k == 1 && r.file[1] == r.file[0])) continue;
            Input& in = inputs[k];
            if (!safe_relative_path(r.file[k])) {
                in.why = "must be relative, inside the mod's folder";
            } else if (!read_(*job.dir + "/" + r.file[k], &in.png, &in.why)) {
                in.why = "can't read it (" + in.why + ")";
            } else {
                uint32_t w = 0, h = 0;  // a size decode_png refuses takes nothing
                if (png_size(in.png, &w, &h) && w <= kMaxTextureFormatSide && h <= kMaxTextureFormatSide) {
                    pixels += size_t{w} * h * 4;
                    width = std::max(width, w);
                    height = std::max(height, h);
                }
            }
        }
        // A wide map and a tall map both expand to the full rectangle before packing.
        // Two uses of the same PNG also hold two images, even though we decode once.
        if ((r.kind == MapRecipe::Kind::subsurface || r.kind == MapRecipe::Kind::packed) && !r.file[0].empty() && !r.file[1].empty())
            pixels = size_t{width} * height * 4 * 2;
        const ByteBudget::Share share(pixels_, pixels);
        RawImage first;  // kept while the second file is the same one
        const ImageLoader load = [&](const std::string& rel, RawImage* image, std::string* why) {
            const int k = !r.file[0].empty() && job.read.empty() && rel == r.file[0] ? 0 : 1;
            job.failed_file = k;
            if (k == 1 && !first.px.empty() && rel == r.file[0]) {
                *image = std::move(first);
                return true;
            }
            Input& in = inputs[k];
            if (!in.why.empty()) {
                *why = in.why;
                return false;
            }
            MapJob::File f;
            if (opt_.record_material) f.bytes = content_hash(in.png.data(), in.png.size());
            if (!decode_png(in.png, kMaxTextureFormatSide, image, why)) return false;
            in.png = Bytes();
            f.image = {rel, image->w, image->h};
            job.read.push_back(std::move(f));
            if (k == 0 && r.file[1] == r.file[0]) first = *image;
            return true;
        };
        RawImage px;
        std::string field;
        if (map_pixels(r, load, &px, &field, &job.why)) {
            job.map = {r.slot, r.what, encode_chain(px, r.format, opt_.cache)};
            job.chain = content_hash(job.map.chain.data.data(), job.map.chain.data.size());
        } else {
            job.failed = true;
        }
        std::vector<size_t> ready;
        {
            std::lock_guard lk(graph_.mu);
            for (const size_t i : job.waiting)
                if (--items_[i].waits == 0) ready.push_back(i);
        }
        for (const size_t i : ready) tasks_.add([this, i] { assemble(i); }, true);  // short, and it moves the count
    }

    // All maps of a material are there: the material from them, its record, and the binding of its inputs to each chain.
    void assemble(size_t i) {
        const MaterialWork& w = work_[i];
        const MaterialDef& def = w.block->def;
        Item& item = items_[i];
        PreparedMaterial& out = out_[i];
        for (size_t m = 0; m < item.jobs.size(); ++m) {
            MapJob& job = *item.jobs[m];
            for (const MapJob::File& f : job.read) out.loaded.push_back(f.image);
            if (job.failed) {
                out.error = def.where + "." + item.recipes[m].field[job.failed_file] + ": " + job.why;
                break;  // the maps after it are not looked at
            }
        }
        std::vector<std::pair<std::string, ContentHash>> files;
        for (size_t m = 0; m < item.jobs.size(); ++m) {
            MapJob& job = *item.jobs[m];
            for (const MapJob::File& f : job.read)
                if (std::none_of(files.begin(), files.end(), [&](const auto& x) { return x.first == f.image.rel; })) files.emplace_back(f.image.rel, f.bytes);
            bool last;
            {
                std::lock_guard lk(graph_.mu);
                last = job.users == 1;
            }
            if (out.error.empty()) {
                // the last user takes the chain, the others a copy (the slot and name are the recipe's, the same for every user)
                if (last)
                    out.maps.push_back(std::move(job.map));
                else
                    out.maps.push_back(job.map);
                out.maps.back().slot = item.recipes[m].slot;
                out.maps.back().what = item.recipes[m].what;
                out.chains.push_back(job.chain);
            }
            std::lock_guard lk(graph_.mu);
            --job.users;
        }
        std::string why;
        if (out.error.empty() && !build_material(def, w.mod->id, out.maps, &out.built, &why)) out.error = def.where + ": " + why;
        if (out.error.empty() && opt_.record_material) try {
                MaterialRecord rec;
                rec.mod = w.mod->id;
                rec.name = def.name;
                rec.definition = w.block->definition;
                rec.files = std::move(files);
                rec.guid = out.built.guid;
                rec.render_flags = out.built.render_flags;
                rec.block_flags = out.built.block_flags;
                rec.tint_bits = out.built.tint_bits;
                rec.subsurface = w.block->def.scattering.has_value();
                rec.definition_text = w.block->definition_text;
                for (const MaterialMap& map : out.maps)
                    rec.maps.push_back({map.slot, map.what, map.chain.width, map.chain.height, map.chain.format, map.chain.cache_key});
                // the binding of this build's inputs to each chain, beside the chains (see bind_key): what a later start's carry checks
                if (opt_.cache.put)
                    for (size_t m = 0; m < out.maps.size(); ++m)
                        if (!out.maps[m].chain.cache_key.empty()) {
                            const std::string& key = out.maps[m].chain.cache_key;
                            opt_.cache.put(bind_key(w.block->definition_text, m, out.maps[m].slot, out.maps[m].chain.format, rec.files), Bytes(key.begin(), key.end()));
                        }
                out.record = std::move(rec);
            } catch (...) {  // a record is a hint for later: losing it (out of memory) costs only that
            }
        if (out.error.empty()) {
            drop_empty(out);
            if (out.record) try {
                    out.record->textures = static_cast<uint32_t>(out.maps.size());
                    out.record->chains = out.chains;
                } catch (...) {
                    out.record.reset();
                }
        }
        finished(w);
    }

    // The tint masks with nothing in them, which build_material left out: no blob is served for them and the budget doesn't count them. The
    // record keeps them among its maps: only their pixels said so.
    static void drop_empty(PreparedMaterial& out) {
        for (size_t i = out.maps.size(); i-- > 0;)
            if (empty_tint_mask(out.maps[i])) {
                out.maps.erase(out.maps.begin() + static_cast<std::ptrdiff_t>(i));
                out.chains.erase(out.chains.begin() + static_cast<std::ptrdiff_t>(i));
            }
    }

    // A carried record (an earlier start's index; a hint, never trusted): used only when it is exactly what this definition makes in this
    // start (the files material_plan says it opens, in that order, each with the recorded bytes now; the maps material_plan says it makes,
    // in that order, slot, name and format) and the texture cache holds every one of its chains. The maps are collected aside and handed
    // over only when all of them came from the cache: anything less and nothing of the record is kept (the material builds in full, as
    // without the index). Null: build in full (*note says why). Any failure here, out of memory included, is a miss.
    const MaterialRecord* carried(const MaterialWork& w, std::vector<MaterialMap>* maps, std::string* note) {
        if (!opt_.carried_material) return nullptr;
        try {
            const MaterialBlock& b = *w.block;
            const MaterialRecord* r;
            {
                std::lock_guard lk(callbacks_);
                r = opt_.carried_material(w.mod->id, b.def.name, b.definition_text);
            }
            if (!r) {
                *note = "not built at an earlier start (or its definition changed)";
                return nullptr;
            }
            if (r->mod != w.mod->id || r->name != b.def.name || r->definition_text != b.definition_text) {
                *note = "its record is for another definition";
                return nullptr;
            }
            const MaterialPlan plan = material_plan(b.def);
            bool same = r->files.size() == plan.inputs.size() && r->maps.size() == plan.maps.size();
            for (size_t i = 0; same && i < plan.inputs.size(); ++i) same = r->files[i].first == plan.inputs[i] && safe_relative_path(plan.inputs[i]);
            for (size_t i = 0; same && i < plan.maps.size(); ++i)
                same = r->maps[i].slot == plan.maps[i].slot && r->maps[i].what == plan.maps[i].what && r->maps[i].format == plan.maps[i].format;
            if (!same) {
                *note = "its record does not match what the definition reads and makes";
                return nullptr;
            }
            for (const auto& [rel, hash] : r->files) {
                Bytes png;
                std::string ignored;
                if (!read_(w.mod->dir + "/" + rel, &png, &ignored)) {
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
                if (!opt_.cache.get || !opt_.cache.get(bind_key(b.definition_text, i, plan.maps[i].slot, plan.maps[i].format, r->files), &bound) ||
                    std::string(bound.begin(), bound.end()) != rm.key) {
                    *note = "no build of these inputs made its " + rm.what + " map from what the record names";
                    return nullptr;
                }
                MaterialMap map;
                if (!chain_from_cache(rm.key, rm.width, rm.height, rm.format, opt_.cache, &map.chain)) {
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
    }

    void take_carried(const MaterialWork& w, const MaterialRecord& from, PreparedMaterial& out) {
        std::string why;
        if (!build_material(w.block->def, w.mod->id, out.maps, &out.built, &why)) {
            out.error = w.block->def.where + ": " + why;
            return;
        }
        for (const MaterialMap& map : out.maps) out.chains.push_back(content_hash(map.chain.data.data(), map.chain.data.size()));
        drop_empty(out);
        if (opt_.record_material) try {  // a record is a hint for later: losing it (out of memory) costs only that
                MaterialRecord rec = from;
                rec.guid = out.built.guid;
                rec.render_flags = out.built.render_flags;
                rec.block_flags = out.built.block_flags;
                rec.tint_bits = out.built.tint_bits;
                rec.subsurface = w.block->def.scattering.has_value();
                rec.textures = static_cast<uint32_t>(out.maps.size());
                rec.chains = out.chains;
                rec.definition = w.block->definition;  // the index keeps the text; define_json's records go by this hash
                out.record = std::move(rec);            // its files and maps as carried
            } catch (...) {
            }
    }

    // A record of this process for this block, whose every file still has the recorded bytes (read and hashed here: an edited, missing
    // or unreadable file is a miss, and the block is built from its textures).
    bool reusable(const MaterialWork& w, MaterialRecord* out) {
        if (!opt_.known_material) return false;
        {
            std::lock_guard lk(callbacks_);
            const MaterialRecord* r = opt_.known_material(w.mod->id, w.block->def.name, w.block->definition);
            if (!r || r->mod != w.mod->id || r->name != w.block->def.name || r->definition != w.block->definition) return false;
            *out = *r;  // the lookup's answer holds until its next call
        }
        for (const auto& [rel, hash] : out->files) {
            Bytes png;
            std::string ignored;
            if (!safe_relative_path(rel) || !read_(w.mod->dir + "/" + rel, &png, &ignored) || !(content_hash(png.data(), png.size()) == hash)) return false;
        }
        return true;
    }

    const std::vector<MaterialWork>& work_;
    const size_t mods_;
    const CookOptions& opt_;
    const ReadFile& read_;
    std::vector<PreparedMaterial> out_;
    std::vector<Item> items_;
    Graph graph_;
    std::mutex callbacks_;  // progress and the record lookups: one call at a time
    std::atomic<size_t> finished_{0}, last_{0};
    Tasks tasks_;
    ByteBudget pixels_;
};

}  // namespace

unsigned cook_threads(unsigned cores) { return std::max(cores > 2 ? cores - 2 : 1u, std::min(cores, 4u)); }

std::vector<PreparedMaterial> prepare_materials(const std::vector<MaterialWork>& work, size_t mods, const CookOptions& opt, const ReadFile& read) {
    if (work.empty()) return {};
    const unsigned threads = opt.threads ? opt.threads : cook_threads(std::thread::hardware_concurrency());
    try {
        return Prepare(work, mods, opt, read, threads, kPixelBytes).run();
    } catch (const std::bad_alloc&) {
    }
    // Out of memory: again with the pixels of one map at a time (what is done is in the cache). A PC that has room for that gets its
    // materials; when this fails too, it is the caller's.
    return Prepare(work, mods, opt, read, threads, 1).run();
}

}  // namespace kvb
