// SPDX-License-Identifier: MIT
// kiln#289. The game's own %k arguments live on its localization records. A mod's records have plain text.
// Prepare a translation for each attainable level when the tree is built. At draw time change only the tag
// argument of the SKILLS description lookup. No game config, effect or writable page record is needed.
#pragma once

#include <algorithm>
#include <array>
#include <charconv>
#include <cmath>
#include <limits>
#include <unordered_map>

#include "tree.h"

namespace kiln::skills::tooltip {

// One unlock or a three-bit level. Slot 1 is also the locked preview and the fixed per-level line.
using Tags = std::array<uint32_t, 8>;
using Descriptions = std::unordered_map<uint32_t, Tags>;

inline bool parse(const json& values, NodeDef& node, std::string& why) {
    if (!values.is_array() || values.empty()) return why = "\"tooltipValues\" needs one entry per %k", false;
    std::vector<TooltipValue> specs;
    for (const auto& v : values) {
        if (!v.is_object() || v.size() != 2 || !v.contains("perLevel") || !v["perLevel"].is_number() ||
            !v.contains("format") || (v["format"] != "percent" && v["format"] != "integer"))
            return why = "\"tooltipValues\" entries need a numeric \"perLevel\" and \"format\" (percent or integer)", false;
        const double n = v["perLevel"].get<double>();
        const bool percent = v["format"] == "percent";
        if ((!percent && std::trunc(n) != n) || !std::isfinite(n * (percent ? 100.0 : 1.0) * (Tags{}.size() - 1)))
            return why = "\"tooltipValues\" needs finite totals and whole numbers for integer values", false;
        specs.push_back({n, percent});
    }
    bool any = false;
    for (const auto& row : node.texts) {
        for (const char* field : {"description", "perLevel"}) {
            if (!row.contains(field) || !row[field].is_string()) continue;
            const auto& text = row[field].get_ref<const std::string&>();
            size_t count = 0;
            for (size_t i = 0; (i = text.find("%k", i)) != std::string::npos; i += 2) ++count;
            if (!count) continue;  // static translations and lines are allowed
            if (count != specs.size())
                return why = std::string("\"tooltipValues\" needs one entry per %k in ") + field, false;
            any = true;
        }
    }
    if (!any) return why = "\"tooltipValues\" needs %k in the node's own description or perLevel text", false;
    node.tooltip_values = std::move(specs);
    return true;
}

inline std::string expand(const std::string& text, const std::vector<TooltipValue>& specs, unsigned level) {
    if (specs.empty()) return text;
    std::string result;
    size_t start = 0;
    for (const auto& v : specs) {
        const size_t at = text.find("%k", start);
        if (at == std::string::npos) return text;
        result.append(text, start, at - start);
        // Round the total, never each level's contribution. Fixed notation is independent of the OS locale.
        const double total = std::round(v.per_level * (v.percent ? 100.0 : 1.0) * level);
        char digits[std::numeric_limits<double>::max_exponent10 + 4];
        const auto end = std::to_chars(digits, digits + sizeof digits, total == 0 ? 0.0 : total, std::chars_format::fixed, 0);
        if (end.ec != std::errc{}) return text;
        result.append(digits, end.ptr);
        if (v.percent) result += '%';
        start = at + 2;
    }
    return result.append(text, start);
}

// Vary the field and level after hashing the whole GUID. XORing a field into the last GUID byte can give
// one node's description the very same id as its neighbour's per-level line. Keep all legacy ids stable.
inline uint32_t tag_for(const NodeDef& n, int field, unsigned level = 1) {
    if (n.tooltip_values.empty() || field == 0) return text_tag(n.guid, field);
    const uint8_t suffix[] = {'%', 'k', static_cast<uint8_t>(field), static_cast<uint8_t>(level)};
    const uint32_t tag = fnv1a(suffix, sizeof suffix, n.id);
    return tag ? tag : 1;
}

inline bool has_placeholder(const NodeDef& n, const char* field) {
    if (!n.texts.is_object()) return false;
    for (const auto& [_, t] : n.texts.items()) {
        if (t.contains(field) && t[field].is_string() &&
            t[field].get_ref<const std::string&>().find("%k") != std::string::npos)
            return true;
    }
    return false;
}

template <class Publish>
Tags publish(const Def& d, Publish&& put) {
    Tags tags{};
    const auto& n = d.node;
    const char* fields[] = {"name", "description", "perLevel"};
    const bool scale_desc = !n.tooltip_values.empty() && d.built_max_level > 1 && has_placeholder(n, "description");
    for (int s = 0; s < 3; ++s) {
        const bool scaled = s == 1 && scale_desc;
        const unsigned levels = scaled ? std::clamp<unsigned>(d.built_max_level, 1, tags.size() - 1) : 1;
        for (unsigned level = 1; level <= levels; ++level) {
            json per = json::object();
            for (const auto& [lang, t] : n.texts.items()) {
                if (!t.contains(fields[s]) || !t[fields[s]].is_string()) continue;
                const auto& text = t[fields[s]].get_ref<const std::string&>();
                per[lang] = s == 0 ? text : expand(text, n.tooltip_values, level);
            }
            if (per.empty()) continue;
            const uint32_t tag = tag_for(n, s, level);
            put(tag, per);
            if (scaled) tags[level] = tag;
        }
    }
    return tags;
}

struct Layout {
    int64_t id = -1, record = -1, max_level = -1, level = -1, low = -1, unlocked = -1;
    bool ok() const {
        return id >= 0 && id < 4096 && record >= 0 && record < 4096 &&
               (record >= id + static_cast<int64_t>(sizeof(uint32_t)) ||
                id >= record + static_cast<int64_t>(sizeof(uintptr_t))) &&
               max_level >= 0 && max_level < 4096 && level == max_level + 1 && low == level + 1 && unlocked == low + 1;
    }
};

// The formatter uses one for a locked or single-unlock node. For an unlocked levelled node the page includes
// its pending increment. Shadow UI writes its own level and a zero increment to this same record.
template <class Event, class Read>
bool select(Event& ev, const Layout& layout, const Descriptions& descriptions, Read&& read) {
    if (!ev.entry || !ev.tag || !layout.ok() || descriptions.empty()) return true;
    const uintptr_t entry = reinterpret_cast<uintptr_t>(ev.entry);
    const uintptr_t entry_span = std::max<uintptr_t>(static_cast<uintptr_t>(layout.id) + sizeof(uint32_t),
                                                     static_cast<uintptr_t>(layout.record) + sizeof(uintptr_t));
    uint32_t id = 0;
    if (entry > UINTPTR_MAX - entry_span || !read(entry + static_cast<uintptr_t>(layout.id), &id, sizeof id)) return false;
    auto it = descriptions.find(id);
    if (it == descriptions.end() || it->second[1] != ev.tag) return true;
    uintptr_t record = 0;
    uint8_t levels[4];
    if (!read(entry + static_cast<uintptr_t>(layout.record), &record, sizeof record) || !record ||
        record > UINTPTR_MAX - static_cast<uintptr_t>(layout.max_level) - sizeof levels ||
        !read(record + static_cast<uintptr_t>(layout.max_level), levels, sizeof levels))
        return false;
    const unsigned level = levels[0] && levels[3] ? levels[1] + levels[2] : 1;
    if (level < it->second.size() && level <= levels[0] && it->second[level]) ev.tag = it->second[level];
    return true;
}

}  // namespace kiln::skills::tooltip
