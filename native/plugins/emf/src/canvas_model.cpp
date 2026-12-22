// SPDX-License-Identifier: MIT
// EMF v35 canvases on Kiln, the part without the game (canvas_model.h). Port of EMF 0.6.24's src/core/canvas.cpp and the
// drawing rules of its overlay (src/core/overlay/overlay.cpp draw_canvases and draw_canvas_markers), MIT, the EMF
// contributors (licenses/EMF-LICENSE.txt).
#include "canvas_model.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace kemf::canvas {

namespace {

constexpr float kMaxUnits = 4096.0f;
constexpr size_t kTextMax = 256;

bool id_ok(const char* id) {
    if (!id) return false;
    const size_t n = std::strlen(id);
    if (n == 0 || n > 48) return false;
    for (size_t i = 0; i < n; ++i) {
        const char c = id[i];
        if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' ||
              c == '-' || c == ':'))
            return false;
    }
    return true;
}

bool fin(float v) { return std::isfinite(v) && std::fabs(v) <= kMaxUnits; }

bool spec_ok(const EmfCanvas& c) {
    return c.size >= sizeof(EmfCanvas) && c.corner <= EMF_CANVAS_BOTTOM_RIGHT && c.shape <= EMF_CANVAS_CIRCLE &&
           fin(c.x) && fin(c.y) && std::isfinite(c.w) && std::isfinite(c.h) && c.w >= 8 && c.w <= 1080 && c.h >= 8 &&
           c.h <= 1080;
}

// how many of a[] a kind uses
int used(uint8_t kind) {
    switch (kind) {
        case EMF_CANVAS_RECT_CMD: return 5;
        case EMF_CANVAS_CIRCLE_CMD: return 4;
        case EMF_CANVAS_LINE: return 5;
        case EMF_CANVAS_TRI: return 6;
        case EMF_CANVAS_TEXT: return 3;
        case EMF_CANVAS_IMAGE: return 9;
        case EMF_CANVAS_FOG:
        case EMF_CANVAS_MARKERS:
        case EMF_CANVAS_MAP: return 3;
        default: return -1;
    }
}

// At most kTextMax bytes of a text, never ending inside a UTF-8 character.
size_t text_cut(const char* text) {
    size_t n = strnlen(text, kTextMax + 1);
    if (n <= kTextMax) return n;
    n = kTextMax;
    size_t lead = n;  // the last character's first byte
    while (lead > 0 && n - lead < 3 && (static_cast<uint8_t>(text[lead - 1]) & 0xC0) == 0x80) --lead;
    if (lead == 0) return n;
    const uint8_t b = static_cast<uint8_t>(text[lead - 1]);
    const size_t length = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
    return lead - 1 + length > n ? lead - 1 : n;
}

bool cmd_same(const CanvasCmd& a, const CanvasCmd& b) {
    return a.kind == b.kind && a.rgba == b.rgba && a.image == b.image && std::memcmp(a.a, b.a, sizeof a.a) == 0 && a.s == b.s;
}

}  // namespace

bool canvas_cmd_ok(const EmfCanvasCmd& c) {
    const int n = used(c.kind);
    if (n < 0) return false;
    if (c.kind == EMF_CANVAS_FOG || c.kind == EMF_CANVAS_MARKERS || c.kind == EMF_CANVAS_MAP) {
        // a world point and metres per unit
        return std::isfinite(c.a[0]) && std::isfinite(c.a[1]) && std::fabs(c.a[0]) <= 1e6f && std::fabs(c.a[1]) <= 1e6f &&
               std::isfinite(c.a[2]) && c.a[2] >= kMinMetresPerUnit && c.a[2] <= 1000;
    }
    for (int i = 0; i < n; ++i)
        if (!fin(c.a[i])) return false;
    switch (c.kind) {
        case EMF_CANVAS_RECT_CMD: return c.a[2] >= 0 && c.a[3] >= 0 && c.a[4] >= 0;
        case EMF_CANVAS_CIRCLE_CMD: return c.a[2] >= 0 && c.a[3] >= 0;
        case EMF_CANVAS_LINE: return c.a[4] >= 0;
        case EMF_CANVAS_TEXT: return c.s && *c.s && c.a[2] > 0 && c.a[2] <= 200;
        case EMF_CANVAS_IMAGE: return c.image != 0 && c.a[2] >= 0 && c.a[3] >= 0;
        default: return true;
    }
}

bool spec_same(const EmfCanvas& a, const EmfCanvas& b) {
    return a.corner == b.corner && a.shape == b.shape && a.hidden == b.hidden && a.x == b.x && a.y == b.y && a.w == b.w &&
           a.h == b.h;
}

CanvasStore::SetResult CanvasStore::set(const std::string& owner, const char* id, const EmfCanvas* c, uint64_t by) {
    if (!id_ok(id)) return SetResult::BadId;
    if (c && !spec_ok(*c)) return SetResult::BadNumbers;
    std::lock_guard<std::mutex> lock(m_);
    const auto it = std::find_if(canvases_.begin(), canvases_.end(), [&](const Canvas& x) { return x.id == id; });
    if (it != canvases_.end() && it->owner != owner) return c ? SetResult::Taken : SetResult::NotFound;
    if (!c) {
        if (it == canvases_.end()) return SetResult::NotFound;
        canvases_.erase(it);
        publish();
        return SetResult::Removed;
    }
    EmfCanvas spec = *c;
    spec.size = sizeof(EmfCanvas);
    spec.pad = 0;
    if (it != canvases_.end()) {
        // the same spec again (a mod that sets it every frame) changes nothing
        if (!spec_same(it->spec, spec) || it->by != by) {
            it->spec = spec;
            it->by = by;
            publish();
        }
        return SetResult::Replaced;
    }
    if (canvases_.size() >= kCanvasMax) return SetResult::Full;
    Canvas n;
    n.owner = owner;
    n.id = id;
    n.serial = next_serial_++;
    if (!next_serial_) next_serial_ = 1;
    n.spec = spec;
    n.by = by;
    canvases_.push_back(std::move(n));
    publish();
    return SetResult::Ok;
}

bool CanvasStore::draw(const std::string& owner, const char* id, const EmfCanvasCmd* cmds, uint32_t count, uint32_t* kept,
                       uint64_t by) {
    if (kept) *kept = 0;
    if (!id) return false;
    std::vector<CanvasCmd> list;
    const uint32_t n = cmds ? std::min<uint32_t>(count, static_cast<uint32_t>(kCanvasCmdsMax)) : 0;
    list.reserve(n);
    for (uint32_t i = 0; i < n; ++i) {
        if (!canvas_cmd_ok(cmds[i])) continue;
        CanvasCmd c;
        c.kind = cmds[i].kind;
        c.rgba = cmds[i].rgba;
        c.image = c.kind == EMF_CANVAS_IMAGE ? cmds[i].image : 0;
        std::copy_n(cmds[i].a, used(c.kind), c.a);  // the rest is not the command's (a C mod may leave it unset)
        if (c.kind == EMF_CANVAS_TEXT) c.s.assign(cmds[i].s, text_cut(cmds[i].s));
        list.push_back(std::move(c));
    }
    // one MAP, one FOG and one MARKERS per list (the last of each): each is a full drawing of the map or the fog
    bool seen_map = false, seen_fog = false, seen_markers = false;
    for (size_t i = list.size(); i-- > 0;) {
        bool* seen = list[i].kind == EMF_CANVAS_MAP       ? &seen_map
                     : list[i].kind == EMF_CANVAS_FOG     ? &seen_fog
                     : list[i].kind == EMF_CANVAS_MARKERS ? &seen_markers
                                                          : nullptr;
        if (!seen) continue;
        if (*seen) list[i].kind = 0;  // left out below
        *seen = true;
    }
    std::erase_if(list, [](const CanvasCmd& c) { return c.kind == 0; });
    std::lock_guard<std::mutex> lock(m_);
    const auto it =
        std::find_if(canvases_.begin(), canvases_.end(), [&](const Canvas& x) { return x.id == id && x.owner == owner; });
    if (it == canvases_.end()) return false;
    if (kept) *kept = static_cast<uint32_t>(list.size());
    const bool same = it->cmds.size() == list.size() &&
                      std::equal(list.begin(), list.end(), it->cmds.begin(), [](const CanvasCmd& a, const CanvasCmd& b) { return cmd_same(a, b); });
    if (same && it->by == by) return true;  // the same list again changes nothing
    it->by = by;
    if (!same) it->cmds = CmdList(std::move(list));
    publish();
    return true;
}

size_t CanvasStore::remove_owner(const std::string& owner) {
    std::lock_guard<std::mutex> lock(m_);
    const size_t n = std::erase_if(canvases_, [&](const Canvas& c) { return c.owner == owner; });
    if (n) publish();
    return n;
}

size_t CanvasStore::clear() {
    std::lock_guard<std::mutex> lock(m_);
    const size_t n = canvases_.size();
    canvases_.clear();
    if (n) publish();
    return n;
}

void CanvasStore::touch() {
    std::lock_guard<std::mutex> lock(m_);
    if (!canvases_.empty()) generation_.fetch_add(1, std::memory_order_release);
}

std::shared_ptr<const std::vector<Canvas>> CanvasStore::view() const {
    std::lock_guard<std::mutex> lock(m_);
    return view_;
}

void CanvasStore::publish() {
    view_ = std::make_shared<const std::vector<Canvas>>(canvases_);
    generation_.fetch_add(1, std::memory_order_release);
}

size_t canvas_first_drawn(const std::vector<CanvasCmd>& cmds, bool map_ready) {
    if (!map_ready) return 0;
    size_t first = 0;
    for (size_t i = 0; i < cmds.size(); ++i)
        if (cmds[i].kind == EMF_CANVAS_MAP) first = i + 1;
    return first;
}

const CanvasCmd* last_map(const std::vector<CanvasCmd>& cmds) {
    for (size_t i = cmds.size(); i-- > 0;)
        if (cmds[i].kind == EMF_CANVAS_MAP) return &cmds[i];
    return nullptr;
}

void canvas_layout(const EmfCanvas& c, float display_w, float display_h, float out[4]) {
    const float k = display_h > 0 ? display_h / 1080.0f : 1.0f;
    const float w = c.w * k, h = c.h * k;
    const bool left = c.corner == EMF_CANVAS_TOP_LEFT || c.corner == EMF_CANVAS_BOTTOM_LEFT;
    const bool top = c.corner == EMF_CANVAS_TOP_LEFT || c.corner == EMF_CANVAS_TOP_RIGHT;
    out[0] = left ? c.x * k : display_w - c.x * k - w;
    out[1] = top ? c.y * k : display_h - c.y * k - h;
    out[2] = w;
    out[3] = h;
}

void canvas_world_to(const float rect[4], float units_w, double cx, double cz, double mpu, double x, double z, float* px,
                     float* py) {
    const double k = units_w > 0 ? rect[2] / units_w : 1.0;  // pixels per canvas unit
    const double m = mpu > 0 ? mpu : 1.0;
    *px = static_cast<float>(rect[0] + rect[2] * 0.5 + (x - cx) / m * k);
    *py = static_cast<float>(rect[1] + rect[3] * 0.5 - (z - cz) / m * k);  // north up
}

MapCanvasPlan map_canvas_plan(const EmfCanvas& c, const CanvasCmd& map, float ui_w, float ui_h) {
    MapCanvasPlan p;
    const double cx = map.a[0], cz = map.a[1], mpu = map.a[2];
    if (map.kind != EMF_CANVAS_MAP || !(ui_w > 0) || !(ui_h > 0) || !std::isfinite(ui_w) || !std::isfinite(ui_h) ||
        !std::isfinite(cx) || !std::isfinite(cz) || !(mpu >= kMinMetresPerUnit) || !(c.w > 0) || !(c.h > 0))
        return p;
    float r[4];
    canvas_layout(c, ui_w, ui_h, r);
    p.clip_x = r[0];
    p.clip_y = r[1];
    p.clip_w = r[2];
    p.clip_h = r[3];
    const double half_w = c.w * mpu * 0.5, half_h = c.h * mpu * 0.5;  // metres, the rectangle's aspect
    p.min_x = cx - half_w;
    p.max_x = cx + half_w;
    p.min_z = cz - half_h;
    p.max_z = cz + half_h;
    p.ok = std::isfinite(p.min_x) && std::isfinite(p.max_x) && std::isfinite(p.min_z) && std::isfinite(p.max_z) &&
           p.max_x > p.min_x && p.max_z > p.min_z && std::isfinite(p.clip_x) && std::isfinite(p.clip_y) && p.clip_w > 0 &&
           p.clip_h > 0;
    return p;
}

bool plan_same(const MapCanvasPlan& a, const MapCanvasPlan& b) {
    return a.ok == b.ok && a.min_x == b.min_x && a.min_z == b.min_z && a.max_x == b.max_x && a.max_z == b.max_z &&
           a.clip_x == b.clip_x && a.clip_y == b.clip_y && a.clip_w == b.clip_w && a.clip_h == b.clip_h;
}

std::vector<FogCell> fog_cells(const float rect[4], float units_w, double cx, double cz, double mpu,
                               const std::function<float(double, double)>& explored) {
    std::vector<FogCell> out;
    if (!explored || !(rect[2] > 0) || !(rect[3] > 0) || !(units_w > 0) || !(mpu > 0)) return out;
    const double k = rect[2] / units_w;                    // pixels per unit
    const double ppm = k / mpu;                            // pixels per metre
    const double span = std::max(rect[2], rect[3]) / ppm;  // metres across
    constexpr int kMaxCells = 72;
    double cell = 8.0;  // whole fog pixels
    while (span / cell > kMaxCells) cell += 8.0;
    const double left = cx - rect[2] * 0.5 / ppm, top = cz + rect[3] * 0.5 / ppm;  // the canvas's north-west corner
    const double x0 = std::floor(left / cell) * cell, z0 = std::ceil(top / cell) * cell;
    for (double z = z0; z > top - rect[3] / ppm - cell; z -= cell)
        for (double x = x0; x < left + rect[2] / ppm + cell; x += cell) {
            const float a = 1.0f - std::clamp(explored(x + cell * 0.5, z - cell * 0.5), 0.0f, 1.0f);
            if (a <= 0.01f) continue;
            float sx, sy;
            canvas_world_to(rect, units_w, cx, cz, mpu, x, z, &sx, &sy);
            const float w = static_cast<float>(cell * ppm);
            // clipped to the rect (this keeps cells off the frame)
            const float x1 = std::max(sx, rect[0]), y1 = std::max(sy, rect[1]);
            const float x2 = std::min(sx + w, rect[0] + rect[2]), y2 = std::min(sy + w, rect[1] + rect[3]);
            if (x2 <= x1 || y2 <= y1) continue;
            out.push_back({x1, y1, x2 - x1, y2 - y1, a});
        }
    return out;
}

namespace {

Item item(ItemKind kind, uint32_t rgba) {
    Item i;
    i.kind = kind;
    i.rgba = rgba;
    return i;
}

void put(Item& i, std::initializer_list<float> v) {
    size_t n = 0;
    for (float f : v) i.a[n++] = f;
}

// A run of fog in a round canvas, cut at the circle: whole where it is inside, else strips, each as wide as the circle is at the
// strip's narrower end. Rectangles and not triangles: the drawer smooths the edges of a triangle, and see-through triangles
// side by side would show every seam.
template <typename Emit>
void round_fog(const FogCell& f, float cx, float cy, float r, Emit&& emit) {
    const auto half = [r](float dy) { return std::fabs(dy) < r ? std::sqrt(r * r - dy * dy) : 0.0f; };
    const auto narrow = [&](float y1, float y2) { return half(std::max(std::fabs(y1 - cy), std::fabs(y2 - cy))); };
    const float bottom = f.y + f.h, right = f.x + f.w, whole = narrow(f.y, bottom);
    if (f.x >= cx - whole && right <= cx + whole) return emit(f);
    const float step = std::max(1.0f, r / 180.0f);
    for (float y = f.y; y < bottom;) {
        const float next = std::min(y + step, bottom);
        const float w = narrow(y, next), x1 = std::max(f.x, cx - w), x2 = std::min(right, cx + w);
        if (x2 > x1) emit(FogCell{x1, y, x2 - x1, next - y, f.alpha});
        y = next;
    }
}

// EMF's draw_canvas_markers in canvas units (a dot's size follows the canvas: 7 of 220 units of height; the edge is 1.5)
void expand_markers(const std::vector<MiniMarker>& markers, const EmfCanvas& spec, const float a[10], bool circle,
                    std::vector<Item>* out) {
    const float rect[4] = {0, 0, spec.w, spec.h};
    const float cx = spec.w * 0.5f, cy = spec.h * 0.5f;
    const float radius = std::min(spec.w, spec.h) * 0.5f, s = 7.0f * spec.h / 220.0f;
    constexpr float kEdgeWidth = 1.5f;
    constexpr uint32_t kEdge = 0x000000b4u;  // black at 180 of 255
    for (const MiniMarker& m : markers) {
        float px, py;
        canvas_world_to(rect, spec.w, a[0], a[1], a[2], m.x, m.z, &px, &py);
        const float dx = px - cx, dy = py - cy;
        if (circle ? dx * dx + dy * dy > radius * radius : (px < 0 || py < 0 || px > spec.w || py > spec.h)) continue;
        const uint32_t fill = m.rgba ? m.rgba : kAccentRgba;
        const size_t first = out->size();
        if (m.shape == EMF_MARKER_SQUARE) {
            Item f = item(ItemKind::RectFill, fill);
            put(f, {px - s, py - s, 2 * s, 2 * s, 0});
            Item e = item(ItemKind::RectLine, kEdge);
            put(e, {px - s, py - s, 2 * s, 2 * s, kEdgeWidth});
            out->push_back(f);
            out->push_back(e);
        } else if (m.shape == EMF_MARKER_CIRCLE || m.shape == EMF_MARKER_NONE) {
            Item f = item(ItemKind::CircleFill, fill);
            put(f, {px, py, s, 0});
            Item e = item(ItemKind::CircleLine, kEdge);
            put(e, {px, py, s, kEdgeWidth});
            out->push_back(f);
            out->push_back(e);
        } else {  // a diamond: two triangles and the four edges
            const float q[4][2] = {{px, py - s * 1.3f}, {px + s, py}, {px, py + s * 1.3f}, {px - s, py}};
            Item t1 = item(ItemKind::Tri, fill), t2 = item(ItemKind::Tri, fill);
            put(t1, {q[0][0], q[0][1], q[1][0], q[1][1], q[2][0], q[2][1]});
            put(t2, {q[0][0], q[0][1], q[2][0], q[2][1], q[3][0], q[3][1]});
            out->push_back(t1);
            out->push_back(t2);
            for (int i = 0; i < 4; ++i) {
                Item e = item(ItemKind::Line, kEdge);
                put(e, {q[i][0], q[i][1], q[(i + 1) % 4][0], q[(i + 1) % 4][1], kEdgeWidth});
                out->push_back(e);
            }
        }
        // no dot reaches past 1.5 times its size and its edge
        if (circle && std::sqrt(dx * dx + dy * dy) + 1.5f * s + kEdgeWidth > radius)
            for (size_t i = first; i < out->size(); ++i) (*out)[i].round = true;
    }
}

}  // namespace

Resolved resolve_canvas(const Canvas& c, const Sources& src) {
    Resolved r;
    if (c.spec.hidden) return r;
    const bool circle = c.spec.shape == EMF_CANVAS_CIRCLE;
    const float rect[4] = {0, 0, c.spec.w, c.spec.h};
    const float centre_x = c.spec.w * 0.5f, centre_y = c.spec.h * 0.5f, radius = std::min(c.spec.w, c.spec.h) * 0.5f;
    for (const CanvasCmd& m : c.cmds) {
        const float* a = m.a;
        switch (m.kind) {
            case EMF_CANVAS_RECT_CMD: {
                Item i = item(a[4] > 0 ? ItemKind::RectLine : ItemKind::RectFill, m.rgba);
                put(i, {a[0], a[1], a[2], a[3], a[4]});
                r.items.push_back(i);
                break;
            }
            case EMF_CANVAS_CIRCLE_CMD: {
                Item i = item(a[3] > 0 ? ItemKind::CircleLine : ItemKind::CircleFill, m.rgba);
                put(i, {a[0], a[1], a[2], a[3]});
                r.items.push_back(i);
                break;
            }
            case EMF_CANVAS_LINE: {
                Item i = item(ItemKind::Line, m.rgba);
                put(i, {a[0], a[1], a[2], a[3], a[4]});
                r.items.push_back(i);
                break;
            }
            case EMF_CANVAS_TRI: {
                Item i = item(ItemKind::Tri, m.rgba);
                put(i, {a[0], a[1], a[2], a[3], a[4], a[5]});
                r.items.push_back(i);
                break;
            }
            case EMF_CANVAS_TEXT: {
                Item i = item(ItemKind::Text, m.rgba);
                put(i, {a[0], a[1], a[2]});
                i.text = m.s;
                r.items.push_back(i);
                break;
            }
            case EMF_CANVAS_IMAGE: {
                const ImageRef ref = src.image ? src.image(m.image) : ImageRef{};
                if (!ref.handle) {
                    if (ref.pending) r.refresh = true;  // the picture comes by itself
                    break;
                }
                const bool whole = a[4] == 0 && a[5] == 0 && a[6] == 0 && a[7] == 0;
                Item i = item(ItemKind::Image, m.rgba);
                i.image = ref.handle;
                put(i, {a[0], a[1], a[2], a[3], whole ? 0.0f : a[4], whole ? 0.0f : a[5], whole ? 1.0f : a[6],
                        whole ? 1.0f : a[7], a[8]});
                r.items.push_back(i);
                break;
            }
            case EMF_CANVAS_FOG: {
                r.refresh = true;  // the fog changes while the player walks
                if (!src.fog) break;
                // cells side by side in a row with the same alpha are one rectangle: the drawer has a few dozen rows to
                // draw, not thousands of cells (the picture is the same)
                std::vector<FogCell> kept;
                for (const FogCell& f : fog_cells(rect, c.spec.w, a[0], a[1], a[2], src.fog)) {
                    if (!kept.empty()) {
                        FogCell& last = kept.back();
                        if (last.y == f.y && last.h == f.h && last.alpha == f.alpha && std::fabs(last.x + last.w - f.x) < 0.01f) {
                            last.w = f.x + f.w - last.x;
                            continue;
                        }
                    }
                    kept.push_back(f);
                }
                const auto emit = [&](const FogCell& f) {
                    const uint32_t alpha = static_cast<uint32_t>((m.rgba & 0xff) * f.alpha);
                    if (!alpha) return;
                    Item i = item(ItemKind::RectFill, (m.rgba & 0xffffff00u) | alpha);
                    put(i, {f.x, f.y, f.w, f.h, 0});
                    r.items.push_back(i);
                };
                for (const FogCell& f : kept)
                    if (circle) round_fog(f, centre_x, centre_y, radius, emit);
                    else emit(f);
                break;
            }
            case EMF_CANVAS_MARKERS:
                r.refresh = true;  // markers move and come and go without a new list
                if (src.markers) expand_markers(src.markers(), c.spec, a, circle, &r.items);
                break;
            case EMF_CANVAS_MAP: r.after_map = static_cast<uint32_t>(r.items.size()); break;  // the game draws it
            default: break;
        }
    }
    return r;
}

}  // namespace kemf::canvas
