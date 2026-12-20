// SPDX-License-Identifier: MIT
// kiln.markers' Gate requests that carry a marker (v1-gate-media): localMarkers.set and playerMarkers.send, as markers.cpp
// answers them. One KilnMarkerSpecEx from an action's arguments, in the words of Kiln.Markers' marker JSON
// (managed/services/Kiln.Markers/Json.cs) and with MarkerSpec's defaults, so a request and Markers.Set / Markers.Send with
// the same inputs give the service the same spec:
//   localMarkers[world].set     {key, position: [x, y, z], text, icon, surfaces, height, maxDistance, priority, rgba,
//   playerMarkers[e:<id>].send   mapLabel, textStyle, showIcon, showDistance, bar, shape}
// Only the representation is read here (the action's schema checked each type and its range); what a marker may be is the
// store's own check (store.cpp validate, server.cpp validate_spec), as for every other caller, in its own words. follow is
// not an argument: a capture lease is a handle of one process, never a request's value.
//
// Both actions were published with no arguments (LocalMarkers.Set(key) and PlayerMarkers.Send(key) build "{}"), so the
// schema keeps every argument optional on the wire; key, position and text, which a marker needs (MarkerSpec's Id,
// Position and Text; marker JSON's required fields), are answered here when a request has none, the service never called.
#pragma once
#include <cmath>
#include <cstdint>
#include <limits>
#include <string>
#include <string_view>

#include "../../core/src/gate_actions.h"
#include "kiln_api.h"
#include "services/kiln_markers.h"

namespace kmk::gate {

// MarkerTextStyle and MarkerShape by their camelCase names (the schema's enum values, in the enums' order)
inline constexpr std::string_view kTextStyles[] = {"none", "playerName", "mapPlayerName", "mapLabel", "placeName",
                                                   "bossName", "title", "notice", "hint"};
inline constexpr std::string_view kShapes[] = {"diamond", "circle", "square", "none"};

template <size_t N>
inline uint32_t index_of(const std::string_view (&names)[N], std::string_view v) {
    for (size_t i = 0; i < N; ++i)
        if (names[i] == v) return static_cast<uint32_t>(i);
    return 0;  // the schema took only these names
}

// An argument the request gives: JSON null is left out, as Args' getters and the schema's check read it.
inline bool given(const kiln::gate::actions::Args& a, std::string_view name) { return !a.json(name).is_null(); }

// a finite double to the spec's float: one beyond float's range is that infinity, which the store refuses in its words
inline float to_float(double d) {
    constexpr double kMax = std::numeric_limits<float>::max();
    if (d > kMax) return std::numeric_limits<float>::infinity();
    if (d < -kMax) return -std::numeric_limits<float>::infinity();
    return static_cast<float>(d);
}

// One request's marker. spec.base.key and .text point into key and text: keep the request where the spec is used.
struct SpecRequest {
    std::string key, text;
    std::string icon;               // a canonical key (type:xxxxxxxx) or an alias; empty with has_icon false: none
    bool has_icon = false;
    bool appearance = false;        // showDistance, bar or shape given: the Ex tail (Kiln.Markers' HasAppearance)
    KilnMarkerSpecEx spec{};
    SpecRequest() = default;
    SpecRequest(const SpecRequest&) = delete;
    SpecRequest& operator=(const SpecRequest&) = delete;
    // the spec to pass: the Ex size with an appearance, else the base (what Markers.Set and Send pass)
    const KilnMarkerSpec* base() const { return &spec.base; }
};

// action: the action's name for the words (set, send). false: why is a gate:range reason, nothing to call.
inline bool spec_from_args(const char* action, const kiln::gate::actions::Args& a, SpecRequest* out, std::string* why) {
    auto needed = [&](const char* name, const char* what) {
        *why = std::string("gate:range: ") + action + ": \"" + name + "\" is required (" + what + "); no marker was " +
               (std::string_view(action) == "send" ? "sent" : "set");
        return false;
    };
    if (!given(a, "key")) return needed("key", "string: the marker's key");
    if (!given(a, "position")) return needed("position", "vec3: where it is, world metres");
    if (!given(a, "text")) return needed("text", "string: its label, may be empty");
    out->key = a.text("key");
    out->text = a.text("text");
    out->has_icon = given(a, "icon");
    out->icon = out->has_icon ? a.text("icon") : std::string();

    KilnMarkerSpec& s = out->spec.base;
    s = KilnMarkerSpec{};
    s.size = sizeof(KilnMarkerSpec);
    s.surfaces = static_cast<uint32_t>(a.integer("surfaces", KILN_MARKER_MAP | KILN_MARKER_COMPASS));
    s.key = KilnStr{out->key.data(), out->key.size()};
    const auto p = a.vec3("position");
    s.position = KilnVec3{p.x, p.y, p.z};
    s.follow = 0;
    s.height = to_float(a.number("height", 0));
    s.max_distance = to_float(a.number("maxDistance", 0));
    s.icon_type = 0;  // the caller resolves icon
    s.rgba = static_cast<uint32_t>(a.integer("rgba", 0xffffffffLL));
    s.priority = static_cast<int32_t>(a.integer("priority", 0));
    s.map_label_mode = a.text("mapLabel", "none") == "nativeTooltip" ? KILN_MARKER_LABEL_NATIVE_TOOLTIP : KILN_MARKER_LABEL_NONE;
    s.text = KilnStr{out->text.data(), out->text.size()};
    s.text_style = index_of(kTextStyles, a.text("textStyle", "none"));
    s.show_icon = a.flag("showIcon", true) ? 1 : 0;

    // the appearance tail, as MarkersNative.Extend builds it
    const bool distance = a.flag("showDistance", false), bar = given(a, "bar"), shape = given(a, "shape");
    out->appearance = distance || bar || shape;
    out->spec.appearance = (distance ? uint32_t{KILN_MARKER_APPEAR_DISTANCE} : 0u) | (bar ? uint32_t{KILN_MARKER_APPEAR_BAR} : 0u) |
                           (shape ? uint32_t{KILN_MARKER_APPEAR_SHAPE} : 0u);
    out->spec.bar = bar ? to_float(a.number("bar", 0)) : 0.0f;
    out->spec.image = 0;
    out->spec.shape = shape ? index_of(kShapes, a.text("shape", "diamond")) : 0u;
    out->spec.reserved = 0;
    if (out->appearance) s.size = sizeof(KilnMarkerSpecEx);
    return true;
}

}  // namespace kmk::gate
