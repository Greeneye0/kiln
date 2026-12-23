// SPDX-License-Identifier: MIT
// keen::RenderMaterialResource: its reader and writer, and a MaterialDef -> the resource and its textures. Layouts and every rule here are in
// docs/re/vfx.md section 5. The reader and writer round-trip the game's own materials byte for byte, which tools/vfxcook/tests checks when the
// game is installed; nothing from the game goes into what is built.
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>

#include "vfxcook.h"

namespace kvb {
namespace {

constexpr size_t kMaterialSize = 40, kImageSize = 96, kFeedbackSize = 12;
// keen::RenderStreamedTexture, at +8 of an image
constexpr size_t kTexContent = 8, kTexTail = 0x28, kTexRanges = 0x48, kTexName = 0x50;

uint32_t rd32(const uint8_t* p) {
    uint32_t v;
    std::memcpy(&v, p, 4);
    return v;
}
uint64_t rd64(const uint8_t* p) {
    uint64_t v;
    std::memcpy(&v, p, 8);
    return v;
}

class Out {
public:
    explicit Out(size_t root) : b(root, 0) {}
    Bytes b;
    size_t reserve(size_t size, size_t align) {
        const size_t at = (b.size() + align - 1) / align * align;
        b.resize(at + size, 0);
        return at;
    }
    void put32(size_t at, uint32_t v) { std::memcpy(&b[at], &v, 4); }
    void array(size_t field, size_t at, uint32_t count) {
        put32(field, static_cast<uint32_t>(static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(field))));
        put32(field + 4, count);
    }
    void string(size_t field, const std::string& s) {
        if (s.empty()) return;
        const size_t at = reserve(s.size(), 1);
        std::memcpy(&b[at], s.data(), s.size());
        array(field, at, static_cast<uint32_t>(s.size()));
    }
    void reference(size_t at, const ContentRef& r) {
        put32(at, r.hash.size);
        put32(at + 4, r.hash.h0);
        put32(at + 8, r.hash.h1);
        put32(at + 12, r.hash.h2);
        put32(at + 0x10, r.category);
        put32(at + 0x14, r.bundle);
        std::memcpy(&b[at + 0x18], &r.sort, 8);
    }
    // keen::RenderStreamedTexture at `tx`, its mip ranges and name behind what is there
    void streamed(size_t tx, const StreamedTexture& t) {
        std::memcpy(&b[tx], &t.width, 2);
        std::memcpy(&b[tx + 2], &t.height, 2);
        b[tx + 4] = t.levels;
        b[tx + 5] = t.format;
        reference(tx + kTexContent, t.content);
        reference(tx + kTexTail, t.tail);
        if (!t.ranges.empty()) {
            const size_t r = reserve(8 * t.ranges.size(), 4);
            array(tx + kTexRanges, r, static_cast<uint32_t>(t.ranges.size()));
            for (size_t k = 0; k < t.ranges.size(); ++k) {
                put32(r + k * 8, t.ranges[k].start);
                put32(r + k * 8 + 4, t.ranges[k].count);
            }
        }
        string(tx + kTexName, t.debug_name);
    }
};

// An encoded chain as the game streams it. Levels a range doesn't start at are the mip tail, kept resident: a second blob, the end of the
// chain (with no ranges, the chain itself). `name` aside, which the caller gives.
StreamedTexture streamed_texture(const EncodedChain& chain, uint32_t category, uint32_t bundle, uint64_t sort) {
    StreamedTexture t;
    t.width = static_cast<uint16_t>(chain.width);
    t.height = static_cast<uint16_t>(chain.height);
    t.levels = static_cast<uint8_t>(chain.levels);
    t.format = chain.format;
    t.content.hash = content_hash(chain.data.data(), chain.data.size());
    t.content.category = category;
    t.content.bundle = bundle;
    t.content.sort = sort;
    for (const StreamRange& r : chain.ranges) t.ranges.push_back(r);
    t.tail.hash = content_hash(chain.data.data() + chain.tail_start, chain.data.size() - chain.tail_start);
    t.tail.category = kCategoryMipTail;
    t.tail.bundle = 0;
    t.tail.sort = t.tail.hash.h2;
    return t;
}

// A blob array or string: where its elements start, or false if they don't fit.
bool array_at(const uint8_t* p, size_t n, size_t field, size_t element, size_t* at, uint32_t* count) {
    if (field + 8 > n) return false;
    const int32_t rel = static_cast<int32_t>(rd32(p + field));
    *count = rd32(p + field + 4);
    if (*count == 0 || rel == 0) {
        *at = 0;
        return *count == 0;
    }
    const int64_t start = static_cast<int64_t>(field) + rel;
    if (start < 0 || static_cast<uint64_t>(start) + uint64_t{*count} * element > n) return false;
    *at = static_cast<size_t>(start);
    return true;
}

ContentRef read_reference(const uint8_t* p) {
    ContentRef r;
    r.hash = {rd32(p), rd32(p + 4), rd32(p + 8), rd32(p + 12)};
    r.category = rd32(p + 0x10);
    r.bundle = rd32(p + 0x14);
    r.sort = rd64(p + 0x18);
    return r;
}

}  // namespace

Bytes write_material(const RenderMaterial& m) {
    Out w(kMaterialSize);
    w.b[0] = m.effect;
    w.b[1] = m.flags;
    w.put32(0x0c, m.signature);
    if (!m.data.empty()) {
        const size_t at = w.reserve(m.data.size(), 1);
        std::memcpy(&w.b[at], m.data.data(), m.data.size());
        w.array(4, at, static_cast<uint32_t>(m.data.size()));
    }
    if (!m.images.empty()) {
        const size_t images = w.reserve(kImageSize * m.images.size(), 8);
        w.array(0x10, images, static_cast<uint32_t>(m.images.size()));
        for (size_t i = 0; i < m.images.size(); ++i) {
            const size_t im = images + kImageSize * i;
            w.put32(im, m.images[i].data_offset);
            w.streamed(im + 8, m.images[i].texture);
        }
    }
    if (!m.feedbacks.empty()) {
        const size_t feedbacks = w.reserve(kFeedbackSize * m.feedbacks.size(), 4);
        w.array(0x18, feedbacks, static_cast<uint32_t>(m.feedbacks.size()));
        for (size_t i = 0; i < m.feedbacks.size(); ++i) {
            const size_t f = feedbacks + kFeedbackSize * i;
            w.put32(f, m.feedbacks[i].data_offset);
            const std::vector<uint32_t>& ix = m.feedbacks[i].images;
            if (!ix.empty()) {
                const size_t a = w.reserve(4 * ix.size(), 4);
                w.array(f + 4, a, static_cast<uint32_t>(ix.size()));
                std::memcpy(&w.b[a], ix.data(), 4 * ix.size());
            }
        }
    }
    w.string(0x20, m.debug_name);
    return std::move(w.b);
}

bool read_material(const uint8_t* p, size_t n, RenderMaterial* out, std::string* why) {
    auto fail = [&](const char* what) {
        *why = what;
        return false;
    };
    if (n < kMaterialSize) return fail("shorter than the resource's 40 bytes");
    RenderMaterial m;
    m.effect = p[0];
    m.flags = p[1];
    m.signature = rd32(p + 0x0c);
    size_t at = 0;
    uint32_t count = 0;
    if (!array_at(p, n, 4, 1, &at, &count)) return fail("data doesn't fit");
    if (count) m.data.assign(p + at, p + at + count);
    if (!array_at(p, n, 0x10, kImageSize, &at, &count)) return fail("images don't fit");
    m.images.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
        const size_t im = at + size_t{i} * kImageSize;
        const size_t tx = im + 8;
        MaterialImage& image = m.images[i];
        image.data_offset = rd32(p + im);
        StreamedTexture& t = image.texture;
        std::memcpy(&t.width, p + tx, 2);
        std::memcpy(&t.height, p + tx + 2, 2);
        t.levels = p[tx + 4];
        t.format = p[tx + 5];
        t.content = read_reference(p + tx + kTexContent);
        t.tail = read_reference(p + tx + kTexTail);
        size_t ra = 0;
        uint32_t rc = 0;
        if (!array_at(p, n, tx + kTexRanges, 8, &ra, &rc)) return fail("mip ranges don't fit");
        t.ranges.resize(rc);
        for (uint32_t k = 0; k < rc; ++k) t.ranges[k] = {rd32(p + ra + size_t{k} * 8), rd32(p + ra + size_t{k} * 8 + 4)};
        size_t sa = 0;
        uint32_t sc = 0;
        if (!array_at(p, n, tx + kTexName, 1, &sa, &sc)) return fail("a texture's name doesn't fit");
        if (sc) t.debug_name.assign(reinterpret_cast<const char*>(p + sa), sc);
    }
    if (!array_at(p, n, 0x18, kFeedbackSize, &at, &count)) return fail("feedbacks don't fit");
    m.feedbacks.resize(count);
    for (uint32_t i = 0; i < count; ++i) {
        const size_t f = at + size_t{i} * kFeedbackSize;
        m.feedbacks[i].data_offset = rd32(p + f);
        size_t ia = 0;
        uint32_t ic = 0;
        if (!array_at(p, n, f + 4, 4, &ia, &ic)) return fail("a feedback's list doesn't fit");
        m.feedbacks[i].images.resize(ic);
        if (ic) std::memcpy(m.feedbacks[i].images.data(), p + ia, size_t{ic} * 4);
    }
    size_t sa = 0;
    uint32_t sc = 0;
    if (!array_at(p, n, 0x20, 1, &sa, &sc)) return fail("the name doesn't fit");
    if (sc) m.debug_name.assign(reinterpret_cast<const char*>(p + sa), sc);
    *out = std::move(m);
    return true;
}

// ---- a MaterialDef to the game's flags ---------------------------------------------------------------------------------------------------
void material_flags(const MaterialDef& d, uint8_t* render, uint32_t* block) {
    // A transparent surface has none: with effect Grid any flag moves the draw off the one pass that takes it (docs/re/shaders.md 2).
    if (is_surface(d)) {
        *render = 0;
        *block = 0;
        return;
    }
    // keen::RenderMaterialFlag. Foliage: on nearly all of the game's materials, weapons and armour included, and nothing reads it for pipelines.
    uint8_t r = kMatFoliage;
    uint32_t b = 0;
    const bool cut = d.alpha_test || d.hashed;
    if (cut) {
        r |= kMatAlphaTested;
        b |= kPbrSampleOpacity;
    }
    if (d.hashed) {
        r |= kMatHashedAlpha;
        b |= kPbrHashedAlpha;
    }
    if (d.double_sided) {
        r |= kMatDoubleSided;
        b |= kPbrFlipBackfaceNormals;
    }
    if (!d.shadows) r |= kMatDisableShadows;
    if (d.dissolve) {
        r |= kMatCanDissolve;
        b |= kPbrDissolve;
    }
    if (d.translucent > 0) {
        r |= kMatTranslucent;
        b |= kPbrFoliageTranslucency;
    }
    if (!d.occlusion.empty() || !d.params.empty()) b |= kPbrSampleAo;
    if (d.contact_shadows) b |= kPbrContactShadows;
    if (!d.frost) b |= kPbrDisableFrost;
    if (!d.snow) b |= kPbrDisableSnow;
    if (!d.wetness) b |= kPbrDisableWetness;
    *render = r;
    *block = b;
}

std::vector<std::string> material_pipelines(uint8_t render, uint8_t effect) {
    if (effect == kEffectGrid) return {"GridRfx_Transparent_GpuCulling2_Instanced"};
    return material_pipelines(render);
}

std::vector<std::string> material_pipelines(uint8_t render) {
    const std::string variant = std::string(render & kMatHashedAlpha ? "_HashedAlpha" : render & kMatAlphaTested ? "_Discard" : "") +
                                (render & kMatDoubleSided ? "_DoubleSided" : "");
    const std::string sided = render & kMatDoubleSided ? "_DoubleSided" : "";
    std::vector<std::string> out = {"Model_Visibility" + variant + "_GpuCulling2_Instanced", "Model_GBuffer" + sided + "_GpuCulling2_Instanced"};
    if (!(render & kMatDisableShadows)) out.push_back("Model_Shadow" + variant + "_GpuCulling2_Instanced");
    return out;
}

// ---- the parameter block -------------------------------------------------------------------------------------------------------------------
namespace {

void set_f(Bytes& b, size_t at, float v) { std::memcpy(&b[at], &v, 4); }
void set_u(Bytes& b, size_t at, uint32_t v) { std::memcpy(&b[at], &v, 4); }

// What every one of the game's single-layer blocks holds where a block says nothing. Slots for textures stay 0: the loader writes handles there.
Bytes pbr_block(const MaterialDef& d, uint32_t flags) {
    Bytes b(kPbrBlockSize, 0);
    set_f(b, kPbrTexCoordScaling, d.uv_scale[0]);
    set_f(b, kPbrTexCoordScaling + 4, d.uv_scale[1]);
    set_f(b, kPbrConstantReflectance, d.reflectance_from_params ? -1.0f : d.reflectance);
    set_f(b, kPbrHeightBlendingRange, 1.0f);
    set_u(b, kPbrEmissiveSwizzle, kSwizzleNone);
    set_u(b, kPbrAlbedoSwizzle, d.vertex_color ? 0u : kSwizzleNone);
    set_u(b, kPbrAoSwizzle, kSwizzleNone);
    set_f(b, kPbrTranslucencyStrength, d.translucent);
    set_f(b, kPbrEmissiveShaderData, d.has_emissive ? d.emissive_strength : 1.0f);
    set_f(b, kPbrEmissiveShaderData + 4, d.emissive_exposure);
    if (d.dissolve) {
        for (int c = 0; c < 3; ++c) set_f(b, kPbrDissolveColor + c * 4, d.dissolve_color[c]);
        set_f(b, kPbrDissolveWidthInv, 1.0f / d.dissolve_width);
        set_f(b, kPbrDissolveParam, 1.0f);
        set_u(b, kPbrDissolveNoiseMap, kDissolveNoiseMap);
        set_f(b, kPbrDissolveNoiseTiling, d.dissolve_tiling);
        set_f(b, kPbrDissolveFadeRange, d.dissolve_fade);
    }
    set_u(b, kPbrFlags, flags);
    return b;
}

uint32_t first_guid_field(const Guid& g);
}  // namespace

Guid material_guid(const MaterialDef& d, const std::string& mod) { return d.replaces ? *d.replaces : block_id(mod, "material", d.id_name); }

namespace {
uint32_t first_guid_field(const Guid& g) {
    uint32_t v;
    std::memcpy(&v, g.b, 4);
    return v;
}

uint8_t unit_byte(float v) { return static_cast<uint8_t>(std::lround(std::clamp(v, 0.0f, 1.0f) * 255.0f)); }

}  // namespace

MaterialPlan material_plan(const MaterialDef& d) {
    // material_maps below, without its pixels: keep the two in step (test_carry.cpp checks them against real builds)
    MaterialPlan p;
    const auto input = [&](const std::string& rel) {
        if (!rel.empty() && std::find(p.inputs.begin(), p.inputs.end(), rel) == p.inputs.end()) p.inputs.push_back(rel);
    };
    if (d.has_emissive) {
        input(d.emissive_map);
        p.maps.push_back({kPbrEmissiveMap, "emissive", kFormatBc7Srgb});
    }
    input(d.albedo);
    p.maps.push_back({kPbrAlbedoMap, "albedo", kFormatBc7Srgb});
    input(d.normal);
    p.maps.push_back({kPbrNormalMap, "normal", kFormatBc5Unorm});
    if (!d.params.empty()) {
        input(d.params);
    } else {
        input(d.metallic_roughness);
        input(d.occlusion);
    }
    p.maps.push_back({kPbrParamsMap, "material", d.reflectance_from_params ? kFormatBc7Unorm : kFormatBc1Unorm});
    return p;
}

bool material_maps(const MaterialDef& d, const ImageLoader& load, const TextureCache& cache, std::vector<MaterialMap>* out, std::string* field, std::string* why) {
    auto read = [&](const std::string& rel, const char* name, RawImage* img) {
        if (load(rel, img, why)) return true;
        *field = name;
        *why = rel + ": " + *why;
        return false;
    };
    // Emissive first: the game's order. A shader without one skips it.
    if (d.has_emissive) {
        RawImage img;
        if (!d.emissive_map.empty()) {
            if (!read(d.emissive_map, d.kind == "emissive" && d.emissive_map == d.albedo ? "albedo" : "emissive", &img)) return false;
            multiply_srgb(&img, d.emissive_color);
        } else {
            img = solid_image(linear_to_srgb_byte(d.emissive_color[0]), linear_to_srgb_byte(d.emissive_color[1]), linear_to_srgb_byte(d.emissive_color[2]), 255);
        }
        out->push_back({kPbrEmissiveMap, "emissive", encode_chain(img, kFormatBc7Srgb, cache)});
    }
    {
        RawImage img;
        if (!d.albedo.empty()) {
            if (!read(d.albedo, "albedo", &img)) return false;
            multiply_srgb(&img, d.tint);
            // The game cuts at alpha 0.5, fixed in its shaders. Another cutoff scales alpha so that it falls at 0.5.
            if ((d.alpha_test || d.hashed) && d.alpha_cutoff != 0.5f)
                for (size_t i = 3; i < img.px.size(); i += 4) img.px[i] = unit_byte(static_cast<float>(img.px[i]) / 255.0f * 0.5f / d.alpha_cutoff);
        } else {
            img = solid_image(linear_to_srgb_byte(d.tint[0]), linear_to_srgb_byte(d.tint[1]), linear_to_srgb_byte(d.tint[2]), 255);
        }
        out->push_back({kPbrAlbedoMap, "albedo", encode_chain(img, kFormatBc7Srgb, cache)});
    }
    {
        RawImage img;
        if (!d.normal.empty()) {
            if (!read(d.normal, "normal", &img)) return false;
            for (size_t i = 0; i < img.px.size(); i += 4) {
                const float x = (static_cast<float>(img.px[i]) / 255.0f - 0.5f) * d.normal_strength + 0.5f;
                float y = (static_cast<float>(img.px[i + 1]) / 255.0f - 0.5f) * d.normal_strength + 0.5f;
                if (d.normal_y_down) y = 1.0f - y;
                img.px[i] = unit_byte(x);
                img.px[i + 1] = unit_byte(y);
                img.px[i + 2] = 0;
                img.px[i + 3] = 255;
            }
        } else {
            img = solid_image(128, 128, 0, 255);
        }
        out->push_back({kPbrNormalMap, "normal", encode_chain(img, kFormatBc5Unorm, cache)});
    }
    {
        // The game's channels: R metallic, G roughness, B occlusion, A reflectance. A number is the value without a map and a factor with one, as in glTF.
        RawImage img;
        const float metal = d.metallic, rough = d.roughness;
        if (!d.params.empty()) {
            if (!read(d.params, "params", &img)) return false;
            const float fm = d.has_metallic ? metal : 1.0f, fr = d.has_roughness ? rough : 1.0f;
            for (size_t i = 0; i < img.px.size(); i += 4) {
                img.px[i] = unit_byte(static_cast<float>(img.px[i]) / 255.0f * fm);
                img.px[i + 1] = unit_byte(static_cast<float>(img.px[i + 1]) / 255.0f * fr);
            }
        } else if (!d.metallic_roughness.empty() || !d.occlusion.empty()) {
            RawImage mr, ao;
            if (!d.metallic_roughness.empty() && !read(d.metallic_roughness, "metallicRoughness", &mr)) return false;
            if (!d.occlusion.empty() && !read(d.occlusion, "occlusion", &ao)) return false;
            const uint32_t w = std::max(mr.w, ao.w), h = std::max(mr.h, ao.h);
            if (!mr.px.empty() && (mr.w != w || mr.h != h)) mr = resize_image(mr, w, h);
            if (!ao.px.empty() && (ao.w != w || ao.h != h)) ao = resize_image(ao, w, h);
            img.w = w;
            img.h = h;
            img.px.resize(size_t{w} * h * 4);
            const float fm = mr.px.empty() || d.has_metallic ? metal : 1.0f, fr = mr.px.empty() || d.has_roughness ? rough : 1.0f;
            for (size_t i = 0; i < img.px.size(); i += 4) {
                img.px[i] = unit_byte((mr.px.empty() ? 1.0f : static_cast<float>(mr.px[i + 2]) / 255.0f) * fm);
                img.px[i + 1] = unit_byte((mr.px.empty() ? 1.0f : static_cast<float>(mr.px[i + 1]) / 255.0f) * fr);
                img.px[i + 2] = ao.px.empty() ? 255 : ao.px[i];
                img.px[i + 3] = 255;
            }
        } else {
            img = solid_image(unit_byte(metal), unit_byte(rough), 255, 255);
        }
        // BC1 as the game's, or BC7 where alpha holds reflectance.
        out->push_back({kPbrParamsMap, "material", encode_chain(img, d.reflectance_from_params ? kFormatBc7Unorm : kFormatBc1Unorm, cache)});
    }
    return true;
}

bool build_material(const MaterialDef& d, const std::string& mod, const std::vector<MaterialMap>& maps, BuiltMaterial* out, std::string* why) {
    uint8_t render = 0;
    uint32_t block = 0;
    material_flags(d, &render, &block);
    RenderMaterial m;
    m.effect = kEffectPbr;
    m.flags = render;
    m.signature = kPbrSignature;
    m.data = pbr_block(d, block);
    m.debug_name = "kiln_" + mod + "_" + d.name;
    const Guid guid = material_guid(d, mod);
    const uint32_t bundle = first_guid_field(guid);
    // In the order the game's own materials list them: the emissive map first, then albedo, normal, params.
    std::vector<uint32_t> feedback;
    uint64_t sort = 0;
    for (const MaterialMap& map : maps) {
        MaterialImage image;
        image.data_offset = map.slot;
        image.texture = streamed_texture(map.chain, kCategoryMaterialChain, bundle, sort);
        image.texture.debug_name = "Material_" + mod + "_" + d.name + "_" + map.what + "_map_0";
        feedback.push_back(static_cast<uint32_t>(m.images.size()));
        m.images.push_back(std::move(image));
        ++sort;
    }
    if (feedback.size() > kMaxFeedbackImages) {
        *why = "uses " + std::to_string(feedback.size()) + " textures: the game's limit for one surface is " + std::to_string(kMaxFeedbackImages);
        return false;
    }
    m.feedbacks.push_back({kPbrLayerFeedback, std::move(feedback)});
    out->guid = guid;
    out->resource = write_material(m);
    out->render_flags = render;
    out->block_flags = block;
    return true;
}

// ---- ground decals -------------------------------------------------------------------------------------------------------------
Bytes write_render_decal(const std::vector<MaterialImage>& images, uint32_t layer_mask, const std::string& debug_name) {
    // keen::RenderDataBlock: debugName, typeSignatureHash, data, patchPoints, textures, textureFeedbacks, in this order behind the root.
    constexpr size_t kRoot = 44, kPatchPoint = 16, kCategory = 0x58;
    Out w(kRoot);
    w.string(0x00, debug_name);
    w.put32(0x08, kDecalSignature);
    const size_t data = w.reserve(kDecalBlockSize, 1);
    w.put32(data + kDecalLayerMask, layer_mask);
    for (const MaterialImage& i : images)
        if (i.data_offset == kDecalScatterMap) w.put32(data + kDecalScatterScale, 0x3f800000u);   // 1.0: black gone, white as it is
    w.array(0x0c, data, kDecalBlockSize);
    // one patch per texture (type 0), then the feedback's (type 1): the loader writes handles to these slots
    const uint32_t n = static_cast<uint32_t>(images.size());
    const size_t patches = w.reserve(kPatchPoint * (n + 1), 4);
    w.array(0x14, patches, n + 1);
    for (uint32_t i = 0; i <= n; ++i) {
        const size_t at = patches + kPatchPoint * i;
        w.b[at] = i == n ? 1 : 0;
        w.put32(at + 4, i == n ? kDecalFeedback : images[i].data_offset);
        w.put32(at + 8, 4);
        w.put32(at + 12, i == n ? 0 : i);
    }
    const size_t textures = w.reserve(kImageSize * n, 8);
    w.array(0x1c, textures, n);
    for (uint32_t i = 0; i < n; ++i) {
        const size_t at = textures + kImageSize * i;
        w.put32(at + kCategory, kDecalTextureCategory);
        w.streamed(at, images[i].texture);
    }
    const size_t feedback = w.reserve(8, 4);
    w.array(0x24, feedback, 1);
    const size_t indices = w.reserve(4 * n, 4);
    w.array(feedback, indices, n);
    for (uint32_t i = 0; i < n; ++i) w.put32(indices + 4 * i, i);
    return std::move(w.b);
}

namespace {
// A decal's scatter map (the game's DecalMaterialData.scatterScaleMap): each texel 255 x (1 - min(1, 2 x the mean alpha of its pixels)),
// so what is at least half painted clears the grass and what is not painted leaves it, as the game's boss decals do. Each side at most
// kDecalScatterSide; both sides are powers of two, so every texel covers the same whole number of pixels.
RawImage scatter_image(const RawImage& img) {
    RawImage out;
    out.w = std::min(img.w, kDecalScatterSide);
    out.h = std::min(img.h, kDecalScatterSide);
    const uint32_t sx = img.w / out.w, sy = img.h / out.h;
    out.px.resize(size_t(out.w) * out.h * 4);
    const uint64_t full = 255ull * sx * sy;   // a texel whose every pixel is opaque
    for (uint32_t y = 0; y < out.h; ++y)
        for (uint32_t x = 0; x < out.w; ++x) {
            uint64_t sum = 0;
            for (uint32_t j = 0; j < sy; ++j)
                for (uint32_t k = 0; k < sx; ++k) sum += img.px[(size_t(y * sy + j) * img.w + x * sx + k) * 4 + 3];
            const uint8_t v = static_cast<uint8_t>(((full - std::min(full, 2 * sum)) * 255 + full / 2) / full);
            uint8_t* p = &out.px[(size_t(y) * out.w + x) * 4];
            p[0] = p[1] = p[2] = v;
            p[3] = 255;
        }
    return out;
}
}  // namespace

bool decal_maps(const DecalDef& d, const ImageLoader& load, const TextureCache& cache, std::vector<MaterialMap>* out, std::string* field, std::string* why) {
    auto read = [&](const std::string& rel, const char* name, RawImage* img) {
        if (load(rel, img, why)) return true;
        *field = name;
        *why = rel + ": " + *why;
        return false;
    };
    RawImage scatter;
    {
        RawImage img;
        if (!read(d.texture, "texture", &img)) return false;
        if (d.flatten_grass > 0) scatter = scatter_image(img);
        // The game adds this colour over what the alpha leaves of the surface, so it must fall with the alpha, in linear light.
        premultiply_srgb(&img);
        out->push_back({kDecalAlbedoMap, "albedo", encode_chain(img, kFormatBc7Srgb, cache)});
    }
    {
        // Always a normal map: without one the game blends a tilted normal into every surface under the decal.
        RawImage img;
        if (!d.normal.empty()) {
            if (!read(d.normal, "normal", &img)) return false;
            for (size_t i = 0; i < img.px.size(); i += 4) {
                img.px[i + 2] = 0;
                img.px[i + 3] = 255;
            }
        } else {
            img = solid_image(128, 128, 0, 255);
        }
        out->push_back({kDecalNormalMap, "normal", encode_chain(img, kFormatBc5Unorm, cache)});
    }
    const auto constant = [&](uint32_t slot, const char* what, float v) {
        const uint8_t byte = unit_byte(v);
        out->push_back({slot, what, encode_chain(solid_image(byte, byte, byte, 255), kFormatBc4Unorm, cache)});
    };
    if (d.roughness != kDecalRoughness) constant(kDecalRoughnessMap, "roughness", d.roughness);
    if (d.metallic != 0) constant(kDecalMetallicMap, "metallic", d.metallic);
    if (d.flatten_grass > 0) out->push_back({kDecalScatterMap, "scatter", encode_chain(scatter, kFormatBc4Unorm, cache)});
    return true;
}

BuiltDecal build_decal(const VfxDef& block, size_t index, const std::string& mod, const std::vector<MaterialMap>& maps) {
    BuiltDecal out;
    out.guid = block_id(mod, "decal", block.id_name + ":" + std::to_string(index));
    const uint32_t bundle = first_guid_field(out.guid);
    const std::string name = mod + "_" + block.name + "_" + std::to_string(index);
    std::vector<MaterialImage> images;
    for (const MaterialMap& map : maps) {
        MaterialImage image;
        image.data_offset = map.slot;
        image.texture = streamed_texture(map.chain, kCategoryDecalChain, bundle, images.size());
        image.texture.debug_name = "Decal_" + name + "_" + map.what;
        images.push_back(std::move(image));
    }
    out.resource = write_render_decal(images, block.decals[index].surfaces, "kiln_" + name);
    return out;
}

// ---- a transparent surface ----------------------------------------------------------------------------------------------------------------
namespace {
uint32_t float_bits(float f) {
    uint32_t u;
    std::memcpy(&u, &f, 4);
    return u;
}
float bits_float(uint32_t u) {
    float f;
    std::memcpy(&f, &u, 4);
    return f;
}
constexpr uint32_t kTagMask = (1u << kGridTagBits) - 1;
float tagged(float value, uint32_t bits) { return bits_float((float_bits(value) & ~kTagMask) | (bits & kTagMask)); }
}  // namespace

Bytes grid_block(const MaterialDef& d, uint32_t tag) {
    Bytes b(kGridBlockSize, 0);
    set_f(b, kGridAxisSize, tagged(kGridFallbackAxis, tag));
    set_f(b, kGridLineSize, tagged(kGridFallbackLine, tag >> kGridTagBits));
    // The stock pattern blends premultiplied colours: the tint (linear, 0..1 from the parser) at two strengths, fine lines and every fifth.
    const float alpha[2] = {kGridFallbackAlpha, std::min(1.0f, kGridFallbackAlpha * 1.5f)};
    for (int c = 0; c < 2; ++c) {
        const uint32_t at = c ? kGridColor1 : kGridColor0;
        for (int k = 0; k < 3; ++k) set_f(b, at + 4 * k, std::clamp(std::isfinite(d.tint[k]) ? d.tint[k] : 1.0f, 0.0f, 1.0f) * alpha[c]);
        set_f(b, at + 12, alpha[c]);
    }
    return b;
}

uint32_t grid_tag(const uint8_t* block, size_t n) {
    if (n < kGridBlockSize) return 0;
    for (uint32_t i = 0; i < kGridWords; ++i)
        if (!std::isfinite(bits_float(rd32(block + 4 * i)))) return 0;
    const uint32_t axis = rd32(block + kGridAxisSize), line = rd32(block + kGridLineSize);
    if ((axis & ~kTagMask) != (float_bits(kGridFallbackAxis) & ~kTagMask) || (line & ~kTagMask) != (float_bits(kGridFallbackLine) & ~kTagMask)) return 0;
    return (axis & kTagMask) | (line & kTagMask) << kGridTagBits;
}

bool build_surface_material(const MaterialDef& d, const std::string& mod, uint32_t tag, BuiltMaterial* out, std::string* why) {
    if (!is_surface(d)) {
        *why = "is not a transparent surface";
        return false;
    }
    if (tag == 0 || tag > kGridMaxTag) {
        *why = "more transparent materials than one start can tell apart (" + std::to_string(kGridMaxTag) + ")";
        return false;
    }
    RenderMaterial m;
    m.effect = kEffectGrid;
    m.flags = 0;
    m.signature = kGridSignature;
    m.data = grid_block(d, tag);
    m.debug_name = "kiln_" + mod + "_" + d.name;
    // No images and no texture feedback: the Grid effect's record holds numbers only, as the game's own non-Pbr materials without textures do
    // (TerraformingCursor: 48 in the archive, data and nothing else).
    out->guid = material_guid(d, mod);
    out->resource = write_material(m);
    out->render_flags = 0;
    out->block_flags = 0;
    return true;
}

}  // namespace kvb
