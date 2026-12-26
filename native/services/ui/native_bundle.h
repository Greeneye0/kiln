// SPDX-License-Identifier: MIT
// gate: binder localRender (read-only values from the current client UI bundle)
// Reflected fields used in Radiance and Deshrouded, Copyright (c) 2026 Greeneye0.
#pragma once
#include <cmath>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

#include "services/kiln_types.h"
#include "services/kiln_ui_native.h"

namespace kui::native_pass {

// Main-thread only. Cache the layout, never a bundle address or the contents of the current frame.
// A text style token indexes a checked field. It can never be used as a byte offset supplied by a mod.
class BundleFields {
    struct Field {
        uint32_t kind, offset, style;
        std::string path;
    };
    std::vector<Field> fields_;

    struct Member {
        const KilnType* type = nullptr;
        KilnTypeInfo info{};
        uint32_t at = 0;

        bool is(std::string_view name) const {
            return info.qualified_name.ptr && std::string_view(info.qualified_name.ptr, info.qualified_name.len) == name;
        }

        // Embedded structs only. A reference, array or optional never becomes a path to another object.
        bool descend(const KilnTypesApi& tp, std::string_view name) {
            if (name.empty()) return false;
            for (int bases = 0; bases != 16; ++bases) {
                if (info.kind != KILN_TYPE_STRUCT || info.field_count > 4096) return false;
                const uint32_t limit = info.type_size;
                for (uint32_t i = 0; i < info.field_count; ++i) {
                    KilnTypeField f{};
                    if (tp.type_field(type, i, &f) != KILN_OK) return false;
                    if (!f.name.ptr || std::string_view(f.name.ptr, f.name.len) != name) continue;
                    type = f.type;
                    if (!type || tp.type_info(type, &info) != KILN_OK || !info.type_size ||
                        f.offset > limit || info.type_size > limit - f.offset) return false;
                    at += static_cast<uint32_t>(f.offset);
                    return true;
                }
                type = info.inner;
                if (!type || tp.type_info(type, &info) != KILN_OK || info.type_size > limit) return false;
            }
            return false;
        }
    };

    static bool resolve(const KilnTypesApi& tp, uint32_t kind, std::string_view path, Field& out) {
        if (!tp.type_by_name || !tp.type_info || !tp.type_field) return false;
        constexpr char root[] = "keen::FbUiBundle";
        Member m;
        m.type = tp.type_by_name({root, sizeof(root) - 1});
        m.info.size = sizeof m.info;
        if (!m.type || tp.type_info(m.type, &m.info) != KILN_OK || !m.is(root) || m.info.type_size > (16u << 20))
            return false;
        for (unsigned depth = 0;; ++depth) {
            const size_t dot = path.find('.');
            if (depth >= 16 || !m.descend(tp, path.substr(0, dot))) return false;
            if (dot == std::string_view::npos) break;
            path.remove_prefix(dot + 1);
        }
        switch (kind) {
            case KILN_UI_NATIVE_STYLE:
                if (!m.is("keen::UiCharacterStyle")) return false;
                out.style = m.at;
                if (!m.descend(tp, "color")) return false;
                [[fallthrough]];
            case KILN_UI_NATIVE_COLOR:
                if (!m.is("keen::UiColor") || !m.descend(tp, "value") ||
                    !m.is("keen::Color") || m.info.type_size != sizeof(uint32_t)) return false;
                break;
            case KILN_UI_NATIVE_METRIC:
                if (m.info.kind != KILN_TYPE_F32 || m.info.type_size != sizeof(float)) return false;
                break;
            case KILN_UI_NATIVE_SIZE:
                if (!m.is("keen::float2") || m.info.type_size != sizeof(float) * 2) return false;
                break;
            case KILN_UI_NATIVE_IMAGE:
                if (!m.is("keen::UiImageReference") || m.info.type_size != sizeof(KilnUiNativeImageRef)) return false;
                break;
            default: return false;
        }
        out.offset = m.at;
        return true;
    }

public:
    bool style_offset(uint32_t token, uint32_t& offset) const {
        if (!token || token > fields_.size() || fields_[token - 1].kind != KILN_UI_NATIVE_STYLE) return false;
        offset = fields_[token - 1].style;
        return true;
    }

    template <typename Read>
    bool read(const KilnTypesApi& tp, uintptr_t bundle, uint32_t kind, std::string_view path,
              KilnUiNativeBundleValue& out, Read read_live) {
        if (!bundle || bundle > UINTPTR_MAX - (16u << 20) || path.empty() || path.size() > 160) return false;
        size_t i = 0;
        while (i < fields_.size() && (fields_[i].kind != kind || fields_[i].path != path)) ++i;
        if (i == fields_.size()) {
            Field f{};
            if (i == 1024 || !resolve(tp, kind, path, f)) return false;
            f.kind = kind;
            f.path = path;
            fields_.push_back(std::move(f));
        }
        const uintptr_t at = bundle + fields_[i].offset;
        out = {};
        switch (kind) {
            case KILN_UI_NATIVE_STYLE:
                out.style = static_cast<uint32_t>(i + 1);
                [[fallthrough]];
            case KILN_UI_NATIVE_COLOR: return read_live(at, out.rgba);
            case KILN_UI_NATIVE_METRIC: return read_live(at, out.x) && std::isfinite(out.x);
            case KILN_UI_NATIVE_SIZE:
                return read_live(at, out.x) && read_live(at + sizeof(float), out.y) &&
                       std::isfinite(out.x) && std::isfinite(out.y);
            case KILN_UI_NATIVE_IMAGE: return read_live(at, out.image);
            default: return false;
        }
    }
};

}  // namespace kui::native_pass
