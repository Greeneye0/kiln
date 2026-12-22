// SPDX-License-Identifier: MIT
// EMF v35 canvases on Kiln, the part without the game (host tests: tests/canvas_test.cpp).
//
// A port of EMF 0.6.24's src/core/canvas.{h,cpp} (MIT, the EMF contributors; licenses/EMF-LICENSE.txt): drawing panels
// that mods own. The store keeps each canvas (its owner's: another mod cannot change or remove it) and its last drawing
// list; readers take an immutable view that is rebuilt on every change. Numbers are checked, a bad command is left out,
// lists past 2048 commands are cut, one MAP, one FOG and one MARKERS stay per list (the last of each).
//
// What EMF's overlay did while it drew, as functions of numbers: canvas_layout (a corner, an offset and a size in units
// of a 1080-pixel screen into pixels), fog_cells and canvas_world_to (the fog and the markers over a world point),
// canvas_first_drawn (what a list puts before its last MAP is under the game's map), and resolve_canvas, which turns a
// list into flat drawing items in canvas units (FOG and MARKERS expanded) for the drawer in Kiln.Ui. map_canvas_plan is
// new on Kiln: the rectangle and the world bounds of the kiln.map canvas that draws the MAP command.
#pragma once
#include <atomic>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "emf/emf_api.h"

namespace kemf::canvas {

constexpr size_t kCanvasMax = 32;
constexpr size_t kCanvasCmdsMax = 2048;
constexpr float kMinMetresPerUnit = 0.01f;  // a closer zoom gives the game's map canvas an endless world to fit

struct CanvasCmd {
    uint8_t kind = 0;
    uint32_t rgba = 0;
    uint32_t image = 0;  // IMAGE: the picture's handle (image_load)
    float a[10] = {};
    std::string s;
};

// A drawing list, shared by the store and every view of it: a change of one canvas copies no other canvas's commands.
class CmdList {
public:
    CmdList() = default;
    explicit CmdList(std::vector<CanvasCmd> v) : p_(std::make_shared<const std::vector<CanvasCmd>>(std::move(v))) {}
    const std::vector<CanvasCmd>& get() const {
        static const std::vector<CanvasCmd> none;
        return p_ ? *p_ : none;
    }
    operator const std::vector<CanvasCmd>&() const { return get(); }
    size_t size() const { return get().size(); }
    bool empty() const { return get().empty(); }
    const CanvasCmd& operator[](size_t i) const { return get()[i]; }
    auto begin() const { return get().begin(); }
    auto end() const { return get().end(); }

private:
    std::shared_ptr<const std::vector<CanvasCmd>> p_;
};

struct Canvas {
    std::string owner, id;
    uint32_t serial = 0;  // never 0 and never another canvas's: a canvas removed and set again has a new one
    EmfCanvas spec{};
    CmdList cmds;
    uint64_t by = 0;  // the calling mod's own KilnOwner at its last set or draw (0: it has none)
};

class CanvasStore {
public:
    enum class SetResult { Ok, Replaced, Removed, BadId, BadNumbers, Full, Taken, NotFound };
    SetResult set(const std::string& owner, const char* id, const EmfCanvas* c, uint64_t by = 0);  // null c removes
    // False when the canvas is not the owner's (or there is none); *kept: the commands kept.
    bool draw(const std::string& owner, const char* id, const EmfCanvasCmd* cmds, uint32_t count, uint32_t* kept,
              uint64_t by = 0);
    size_t remove_owner(const std::string& owner);
    size_t clear();
    // What the lists are drawn from changed as a whole (the world went): the next reader reads again. Nothing without a canvas.
    void touch();
    std::shared_ptr<const std::vector<Canvas>> view() const;  // any thread
    // Goes up by one whenever a canvas or a list changes (a set or draw that changes nothing leaves it). Lock-free.
    uint32_t generation() const { return generation_.load(std::memory_order_acquire); }

private:
    void publish();  // m_ held
    mutable std::mutex m_;
    std::vector<Canvas> canvases_;
    std::shared_ptr<const std::vector<Canvas>> view_ = std::make_shared<const std::vector<Canvas>>();
    std::atomic<uint32_t> generation_{0};
    uint32_t next_serial_ = 1;
};

bool canvas_cmd_ok(const EmfCanvasCmd& c);
bool spec_same(const EmfCanvas& a, const EmfCanvas& b);

// The first command EMF's overlay draws: the game draws the MAP command before anything else, so what a list puts before
// its last MAP is under the map and drawn only when the map is not (map_ready false).
size_t canvas_first_drawn(const std::vector<CanvasCmd>& cmds, bool map_ready);
// The last MAP command of a list, or null.
const CanvasCmd* last_map(const std::vector<CanvasCmd>& cmds);
// The canvas's rect in display pixels: x, y, w, h.
void canvas_layout(const EmfCanvas& c, float display_w, float display_h, float out[4]);
// A world point in display pixels for a command centred on (cx, cz) at `mpu` metres per canvas unit, in a canvas
// `units_w` units wide drawn at `rect` (north up).
void canvas_world_to(const float rect[4], float units_w, double cx, double cz, double mpu, double x, double z, float* px,
                     float* py);

// The kiln.map canvas of a MAP command: `clip` is the canvas's rectangle in the game's UI units (the canvas laid out
// against the UI canvas, 1080 canvas units = the UI canvas's height), the world bounds put the command's point at its
// centre at `mpu` metres per canvas unit, with the bounds' aspect the rectangle's (kiln.map fits the shorter side, so the
// map fills it at exactly that scale). Not ok without a UI canvas size or with numbers that are not finite.
struct MapCanvasPlan {
    bool ok = false;
    double min_x = 0, min_z = 0, max_x = 0, max_z = 0;
    float clip_x = 0, clip_y = 0, clip_w = 0, clip_h = 0;
};
MapCanvasPlan map_canvas_plan(const EmfCanvas& c, const CanvasCmd& map, float ui_w, float ui_h);
bool plan_same(const MapCanvasPlan& a, const MapCanvasPlan& b);

// The fog of war over a canvas: cells of whole 8 m fog pixels, at most 72 across, each with the unexplored share as its
// alpha (explored cells are left out). `explored(x, z)` answers 0..1.
struct FogCell {
    float x, y, w, h, alpha;
};
std::vector<FogCell> fog_cells(const float rect[4], float units_w, double cx, double cz, double mpu,
                               const std::function<float(double, double)>& explored);

// ---- the list as flat items in canvas units, for the drawer ----
enum class ItemKind : uint32_t { RectFill = 1, RectLine, CircleFill, CircleLine, Line, Tri, Text, Image };
struct Item {
    ItemKind kind = ItemKind::RectFill;
    uint32_t rgba = 0;
    uint64_t image = 0;  // Image: the kiln.ui image handle
    // RectFill / RectLine: x, y, w, h, line width (a[4]); CircleFill / CircleLine: cx, cy, r, line width (a[3]);
    // Line: x1, y1, x2, y2, width; Tri: three points; Text: x, y (centre), size; Image: x, y, w, h, u0, v0, u1, v1, turn
    float a[9] = {};
    bool round = false;  // it crosses the edge of a round canvas: the drawer cuts it at the circle
    std::string text;
};
// A marker of a MARKERS command (a marker mods flagged EMF_MARKER_MINIMAP), already placed in the world.
struct MiniMarker {
    double x = 0, z = 0;
    uint32_t rgba = 0;  // 0: the accent colour
    uint8_t shape = 0;  // EMF_MARKER_DIAMOND ...
};
struct ImageRef {
    uint64_t handle = 0;   // the kiln.ui image; 0 while there is none
    bool pending = false;  // it will come (the picture is still drawing or loading): read again
};
struct Sources {
    std::function<float(double, double)> fog;                        // null: no fog copy (FOG draws nothing)
    std::function<const std::vector<MiniMarker>&()> markers;         // called at most once per resolve
    std::function<ImageRef(uint32_t)> image;                         // null: no pictures
};
struct Resolved {
    std::vector<Item> items;
    uint32_t after_map = 0;  // index of the first item after the last MAP command (0 without a MAP)
    bool refresh = false;    // FOG, MARKERS or a picture that is not there yet: the items change without a new call
};
// A round canvas's circle is the one inscribed in its rectangle. What EMF keeps inside it is FOG and MARKERS: the fog comes cut
// (strips at most a unit high, or 1/360 of the circle, where it meets the edge), a marker whose centre is outside is left out
// and one that reaches over the edge has Item::round. A hidden canvas has no items and asks for no refresh.
constexpr uint32_t kAccentRgba = 0xC0B074FFu;  // EMF's default accent: a marker without a colour
Resolved resolve_canvas(const Canvas& c, const Sources& src);

}  // namespace kemf::canvas
