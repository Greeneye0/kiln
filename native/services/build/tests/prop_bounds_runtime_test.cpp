// SPDX-License-Identifier: MIT
// Production scanner, resolver and coverage calls with synthetic service leaves.
#define KILN_BUILD_PROP_BOUNDS_TEST
#include "../props.cpp"
#include "services/kiln_assets.h"
#include "services/kiln_gamedata.h"
#include <cassert>
#include <cstdio>

namespace {
KilnApi api{};
KilnSpawnApi spawn{};
KilnWorldApi world{};
KilnQueriesApi queries{};
KilnModelRefApi model{};
KilnGamedataApi gd{};
KilnCapsApi caps_api{};
KilnAssetsApi assets{};
bool gd_on = true;
// A template's resource: kiln.gamedata reads it at `gd_at`, kiln.assets serves `served`. 0 / null: none.
std::vector<uint8_t> resource(64, 1), moved(64, 1);
const uint8_t* gd_at = nullptr;
const uint8_t* served = nullptr;
bool gd_missing = false, edit_in_find = false, edit_in_read = false;
// The template with id `shelf_id` answers `shelf_modes` as its collider modes; every other one the lone Root `shape`.
uint32_t shelf_id = 0;
std::string shelf_modes;
double root_x = 500, leaf_x = 1000;  // where the two entities stand, once the test moves them
float leaf_scale = 1;
std::map<std::string, std::pair<uint32_t, uint32_t>> reported_caps;
uint32_t template_reads = 0;
std::string shape = R"({"$type":"BoxColliderData","enabled":true,"offset":{"x":-490,"y":0,"z":0},"orientation":{"x":0,"y":0,"z":0,"w":1},"shape":{"halfSize":{"x":1,"y":1,"z":1}}})";
bool mismatched = false, absent = false;
KilnWorldLifetimeInternalApi ledger{};
bool ledger_on = false, bad_count = false, bad_size = false;
uint32_t replaced = 0, stamp[2] = {7, 9}, coverage_cells = 1;
bool short_coverage = false, skipped_record = false;
uint32_t side = KILN_SIDE_CLIENT, reads = 0, resolves = 0, count = 3;
uint64_t session = 1;
uintptr_t storage_world = 100;
bool entities = true;
enum class ModelCase { Shared, Missing, Contradictory, WrongTemplate, Truncated, Empty, BadBounds };
ModelCase second = ModelCase::Shared;
bool child = false, missing_pose = false;
uint32_t template_flags = 0, transforms = 0;
uint32_t walks = 0, item_reads = 0;
bool helper = false, linked = false, missing = false, faulty = false, cycle = false, midstep = false, qualified = true, expired = false, player_spawned = false;
const void* service(KilnStr key, uint32_t) {
    if (kb::sv(key) == KILN_GAMEDATA_SERVICE) return gd_on ? &gd : nullptr;
    if (kb::sv(key) == KILN_CAPS_SERVICE) return &caps_api;
    if (kb::sv(key) == KILN_ASSETS_SERVICE) return served ? &assets : nullptr;
    if (kb::sv(key) == KILN_WORLD_LIFETIME_INTERNAL_SERVICE && ledger_on) return &ledger;
    if (kb::sv(key) == KILN_QUERIES_SERVICE) return &queries;
    if (kb::sv(key) == KILN_MODEL_REF_SERVICE) return missing ? nullptr : &model;
    return nullptr;
}
}  // namespace

namespace kb {
const KilnApi* g_api = &api;
const KilnSpawnApi* g_spawn = &spawn;
const KilnWorldApi* g_world = &world;
KilnOwner g_owner{};
Features F{};
bool world_running() { return session != 0; }
bool tick_thread() { return true; }
uintptr_t server_world() { return session ? 100 : 0; }
uint32_t fnv1a(std::string_view s, uint32_t h) {
    for (char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}
bool seh_copy(void* dst, const void* src, size_t n) { std::memcpy(dst, src, n); return true; }
}  // namespace kb

static void composed_shapes() {
    // The two rotations cancel. The offset is rotated by the part alone
    // (cos=3/5, sin=4/5), and only scale.x enters the collider transform.
    const kpb::Pose part{{-10, 2, -4}, {0, 0, 1, 2}, {-2, 3, 4}};
    kpb::Shape s{kpb::Shape::BoxShape, {5, 0, 0}, {0, 0, -1, 2}, {1, -4, 3}};
    kpb::Box box{};
    assert(kpb::shape_box(s, part, &box));
    assert(box.min[0] == -18 && box.min[1] == -14 && box.min[2] == -10);
    assert(box.max[0] == -14 && box.max[1] == 2 && box.max[2] == 2);
    // The tilted cylinder runs from (-16,-6,-4) to (0,-18,-4).
    // Its discs project to radii 6, 8 and 10 on the three world axes.
    s.kind = kpb::Shape::Cylinder;
    s.rotation[2] = 0;
    s.radius = 5;
    s.length = 10;
    assert(kpb::shape_box(s, part, &box));
    assert(box.min[0] == -22 && box.min[1] == -26 && box.min[2] == -14);
    assert(box.max[0] == 6 && box.max[1] == 2 && box.max[2] == 6);
    // Direct shape_box calls reject zero local rotation, negative radius, non-finite inputs and unknown kind.
    kpb::Shape bad = s;
    bad.rotation[3] = 0;
    assert(!kpb::shape_box(bad, part, &box));
    bad = s;
    bad.radius = -0.5f;
    assert(!kpb::shape_box(bad, part, &box));
    bad = s;
    bad.offset[1] = NAN;
    assert(!kpb::shape_box(bad, part, &box));
    bad = s;
    bad.length = INFINITY;
    assert(!kpb::shape_box(bad, part, &box));
    bad = s;
    bad.kind = static_cast<kpb::Shape::Kind>(99);
    assert(!kpb::shape_box(bad, part, &box));
    bad = {kpb::Shape::BoxShape, {0, 0, 0}, {0, 0, 0, 1}, {1, NAN, 1}};
    assert(!kpb::shape_box(bad, part, &box));
}

int main() {
    composed_shapes();
    api.size = sizeof api;
    api.service = &service;
    api.side = [] { return side; };
    api.feature = [](KilnStr k) { return kb::sv(k) == "world.entities" ? entities : qualified; };
    world.server_world = [] { return storage_world; };
    kb::F.props = kb::F.read = true;
    world.header = {sizeof world, KILN_WORLD_VERSION};
    world.in_program = [] { return uint32_t(midstep); };
    world.game_world_session = [](uint32_t) { return session; };
    world.entity_count = [] { return count + uint32_t(skipped_record); };
    world.transform = [](KilnEntity e, KilnTransform* t) -> KilnResult {
        ++transforms;
        if (e == 5001 && missing_pose) return KILN_ERR_NOT_FOUND;
        if (e == 5001 && child) {
            t->position = {25, 12, 30};
            t->rotation[1] = t->rotation[3] = 1;
            t->scale[0] = -2;
            t->scale[1] = 3;
            t->scale[2] = 0.5f;
            return KILN_OK;
        }
        t->position = {e == 5000 ? 500.0 : 1000.0, 5, 5};
        t->rotation[3] = t->scale[0] = t->scale[1] = t->scale[2] = 1;
        return KILN_OK;
    };
    world.component = [](KilnEntity id, uint32_t hash, uint32_t* n) -> const void* {
        if (hash == kb::kUsedItem) ++item_reads;
        if (helper && hash == kb::kUsedItem && id == 5001) return nullptr;
        if (linked && id == 5002) return nullptr;  // the linking helper: no pose, no UsedItem
        static uint32_t item = 1;
        *n = sizeof item;
        return hash == kb::kUsedItem ? &item : nullptr;
    };
    spawn.header = {sizeof spawn, KILN_SPAWN_VERSION};
    spawn.find = [](const KilnGuid*, KilnStr, KilnVec3, double radius, KilnEntity* out, size_t cap, size_t* n) -> KilnResult {
        ++walks;
        if (bad_count) { *n = SIZE_MAX; return KILN_OK; }
        if (bad_size && cap) { *n = 0; return KILN_ERR_BUFFER_TOO_SMALL; }
        if (bad_size) { *n = 0; return KILN_OK; }
        if (count > 8192) {
            *n = count;
            for (size_t i = 0; i < cap && i < count; ++i) out[i] = static_cast<KilnEntity>(5000 + i);
            return KILN_OK;
        }
        assert(radius == 0 && cap >= 3);
        out[0] = 5001;
        out[1] = 5000;
        out[2] = linked ? 5002 : 5000;
        *n = count;
        return KILN_OK;
    };
    spawn.entity_info = [](KilnEntity e, KilnEntitySnapshot* s) -> KilnResult {
        ++reads;
        if (e == 5001 && helper) return KILN_ERR_NOT_FOUND;
        // kiln.spawn fills the record's parent before answering NOT_FOUND for a helper without template and pose
        if (linked && e == 5002) {
            s->parent = 5000;
            return KILN_ERR_NOT_FOUND;
        }
        if (e == 5001 && faulty) return KILN_ERR_UNAVAILABLE;
        if (cycle) s->parent = e;
        if (player_spawned && (e == 5000 || (!child && e == 5001))) s->parent = 1;
        if (child && e == 5001) s->parent = linked ? 5002 : 5000;
        s->template_guid.b[0] = e == 5001 && (second != ModelCase::Shared || child) ? 3 : 2;
        s->has_template = 1;
        return KILN_OK;
    };
    spawn.template_get = [](const KilnGuid*, KilnTemplateInfo* t) -> KilnResult { t->flags = template_flags; return KILN_OK; };
    queries.header = {sizeof queries, KILN_QUERIES_VERSION};
    queries.coverage = [](uint32_t, const KilnVec3* lo, const KilnVec3*, KilnQueryCoverage* c) -> KilnResult {
        c->resident = lo->x >= 0;
        c->cells = c->resident ? coverage_cells : 0;
        if (short_coverage) --c->size;
        if (expired) ++session;
        return KILN_OK;
    };
    model.header = {sizeof model, KILN_MODEL_REF_VERSION};
    model.status = [](KilnModelRefStatus* s) -> KilnResult { s->layout_ok = qualified; return KILN_OK; };
    model.resolve = [](const KilnModelRef* ref, KilnModelDescriptor* d) -> KilnResult {
        ++resolves;
        if (replaced) ++stamp[replaced - 5000];
        d->flags = KILN_MODEL_HAS_MODEL | KILN_MODEL_HAS_BOUNDS | KILN_MODEL_HAS_GEOMETRY | KILN_MODEL_HAS_TEMPLATE;
        std::memcpy(d->template_guid, ref->template_guid, sizeof d->template_guid);
        d->model_guid[0] = 7;
        d->generation = 1;
        d->source = KILN_MODEL_SOURCE_RESOURCE;
        d->lod_count = d->mesh_count = d->material_count = 1;
        if (ref->template_guid[0] == 3) {
            switch (second) {
            case ModelCase::Shared: break;
            case ModelCase::Missing: return KILN_ERR_NOT_FOUND;
            case ModelCase::Contradictory: d->flags |= KILN_MODEL_NO_RESOURCE; break;
            case ModelCase::WrongTemplate: ++d->template_guid[0]; break;
            case ModelCase::Truncated: d->size = 8; break;
            case ModelCase::Empty:
                d->flags = KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_NO_RESOURCE;
                d->model_guid[0] = 0;
                d->source = KILN_MODEL_SOURCE_NONE;
                d->lod_count = d->mesh_count = d->material_count = 0;
                break;
            case ModelCase::BadBounds: d->local_min[1] = NAN; break;
            }
            d->local_min[0] = -3;
            d->local_max[0] = 4;
            d->local_max[1] = 5;
            d->local_max[2] = 6;
            return KILN_OK;
        }
        d->local_min[0] = -499;
        d->local_max[0] = 499;
        return KILN_OK;
    };
    KilnBuildOverlapQuery q{};
    q.size = sizeof q;
    q.extent = KILN_BUILD_EXTENT_MODEL;
    q.filter = KILN_BUILD_PROPS_PLACED;
    q.max = {10, 10, 10};
    KilnBuildOverlapResult r{};
    r.size = sizeof r;
    KilnBuildPropGeometry hit{};
    hit.size = sizeof hit;
    auto query = [&] { return kb::props_overlapping(&q, &hit, 1, &r); };
    assert(query() == KILN_OK && r.complete && r.count == 1 && r.scanned == 2 && hit.prop.entity == 5000);
    assert(reads == 2 && resolves == 1);
    assert(transforms == 2 && item_reads == 2);
    assert(hit.prop.position.x == 500 && hit.model_min[0] == 1 && hit.model_max[0] == 999);
    // A separate unknown root cannot erase a giant hit or turn a partial answer into a complete one.
    for (auto mode : {ModelCase::Missing, ModelCase::BadBounds, ModelCase::Contradictory,
                      ModelCase::WrongTemplate, ModelCase::Truncated}) {
        second = mode;
        assert(query() == KILN_OK && !r.complete && r.scanned == 2 && r.undecided == 1 &&
               (r.incomplete & KILN_BUILD_OVERLAP_MODEL_UNKNOWN) && r.count == 1 && hit.prop.entity == 5000);
        assert(kb::prop_geometry(5001, &hit) == KILN_OK && hit.model_reason && !hit.flags);
    }
    second = ModelCase::Empty;
    assert(query() == KILN_OK && r.complete && r.count == 1 && !r.undecided);
    assert(kb::prop_geometry(5001, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL_NONE));
    child = true;
    second = ModelCase::Missing;
    assert(query() == KILN_OK && !r.complete && r.undecided == 1 && !r.count);
    second = ModelCase::Shared;
    missing_pose = true;
    assert(query() == KILN_OK && !r.complete && r.undecided == 1 && !r.count);
    missing_pose = false;
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && hit.parts == 2 && hit.model_max[1] == 27 &&
           hit.model_max[2] == 38 && hit.model_min[2] == 5);
    q.min = q.max = {28, 27, 38};
    assert(query() == KILN_OK && r.complete && r.scanned == 1 && r.count == 1 && hit.prop.entity == 5000);
    // A posed part below a helper record without template or pose still belongs to the prop: its box is measured.
    linked = true;
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL) && hit.parts == 3 &&
           hit.model_max[1] == 27 && hit.model_max[2] == 38 && hit.model_min[2] == 5);
    assert(query() == KILN_OK && r.complete && r.scanned == 1 && r.count == 1 && hit.prop.entity == 5000 &&
           hit.parts == 3);
    linked = false;
    q.min = {};
    q.max = {10, 10, 10};
    child = false;
    q.filter = KILN_BUILD_PROPS_SAVED;
    // An absent FLAG_KNOWN means save status is unverified, not that the template is unsaved.
    assert(query() == KILN_OK && !r.complete && !r.count && (r.incomplete & KILN_BUILD_OVERLAP_FILTER));
    template_flags = KILN_TEMPLATE_FLAG_KNOWN;
    assert(query() == KILN_OK && r.complete && r.count == 1);
    template_flags |= KILN_TEMPLATE_FLAG_DO_NOT_SAVE;
    assert(query() == KILN_OK && r.complete && !r.count);
    template_flags = 0;
    q.filter = KILN_BUILD_PROPS_PLACED;
    helper = true;
    reads = 0;
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL) && reads == 2);
    assert(query() == KILN_OK && r.complete && r.count == 1 && r.scanned == 1);
    helper = false;
    q.min.x = -1;
    assert(query() == KILN_OK && !r.complete && r.count == 1);
    q.min.x = 0;
    queries.header.size = 192;
    assert(query() == KILN_OK && !r.complete && r.count == 1);
    queries.header.size = sizeof queries;
    for (auto* fault : {&faulty, &cycle, &expired}) {
        *fault = true;
        assert(query() != KILN_OK || !r.complete);
        *fault = false;
    }
    count = 0;
    assert(query() == KILN_OK && r.complete && r.count == 0);
    storage_world = 200;  // nonzero generation, but the component reader is still bound to another world
    assert(query() != KILN_OK || !r.complete);
    assert(kb::prop_geometry(5000, &hit) == KILN_ERR_UNAVAILABLE);
    storage_world = 100;
    entities = false;
    assert(query() != KILN_OK || !r.complete);
    entities = true;
    side = KILN_SIDE_SERVER;
    assert(query() == KILN_OK && !r.complete && !r.count);
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && hit.flags == 0 && hit.model_reason == KILN_BUILD_GEO_REASON_NO_MODEL_DATA);
    // Server data has collision shapes even without RenderModel. This landmark
    // reaches the query with a rotated/offset shape while its anchor is at x=500.
    gd.header = {sizeof gd, KILN_GAMEDATA_VERSION};
    gd.count = [](uint32_t section) { return section == KILN_GD_TEMPLATES ? 2u : 0u; };
    gd.find = [](uint32_t section, KilnStr key, KilnGdEntry* e) -> KilnResult {
        e->section = section;
        e->guid[0] = 2;
        char k[16];
        std::snprintf(k, sizeof k, "0x%08x", kmr::fnv_guid(e->guid));
        if (kb::sv(key) != k) e->guid[0] = 3;
        e->id = kmr::fnv_guid(e->guid);
        if (mismatched) e->guid[1] = 1;
        e->address = reinterpret_cast<uint64_t>(gd_at);
        if (edit_in_find) {  // a data edit still waiting for the entry lands before find answers
            edit_in_find = false;
            ++resource[10];
            shape.replace(shape.find("-490"), 4, "-491");
        }
        return gd_missing ? KILN_ERR_NOT_FOUND : KILN_OK;
    };
    gd.get_json = [](uint32_t section, uint32_t id, KilnStr path, char* buf, size_t cap, size_t* len) -> KilnResult {
        ++template_reads;
        if (replaced) ++stamp[replaced - 5000];
        if (edit_in_read) {
            ++resource[11];
            shape.replace(shape.find("-490"), 4, "-492");
        }
        assert(section == KILN_GD_TEMPLATES && kb::sv(path) == "ColliderResourceComponent");
        std::string data = absent ? R"({"error":"no component ColliderResourceComponent"})" :
            R"({"type":"keen::ecs::ColliderResourceComponent","value":{"colliders":[{"attachmentSlot":"Root","dataArray":[)" + shape + "]}]}}";
        if (id == shelf_id) data = R"({"type":"keen::ecs::ColliderResourceComponent","value":{"colliders":)" + shelf_modes + "}}";
        *len = data.size();
        if (cap <= data.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, data.c_str(), data.size() + 1);
        return absent ? KILN_ERR_NOT_FOUND : KILN_OK;
    };
    count = 3;
    q.extent = KILN_BUILD_EXTENT_COLLIDER;
    gd.header.size = offsetof(KilnGamedataApi, get_json);
    assert(query() == KILN_OK && !r.complete && !r.count && !template_reads &&
           r.incomplete == KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN);
    gd.header.size = sizeof gd;
    assert(query() == KILN_OK && r.complete && r.scanned == 2 && r.count == 1 && hit.prop.entity == 5000);
    assert(template_reads == 1 && hit.model_min[0] == 9 && hit.model_max[0] == 11);
    assert(hit.flags == (KILN_BUILD_GEO_COLLIDER | KILN_BUILD_GEO_MATCH_COLLIDER));
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && hit.flags == KILN_BUILD_GEO_COLLIDER);
    mismatched = true;
    assert(query() == KILN_OK && !r.complete && r.undecided == 2 && !r.count &&
           (r.incomplete & KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN));
    mismatched = false;
    absent = true;
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && hit.flags == KILN_BUILD_GEO_COLLIDER_NONE);
    assert(query() == KILN_OK && r.complete && !r.count);
    absent = false;
    const auto original = shape;
    shape += R"(,{"$type":"UnknownShape"})";
    assert(query() == KILN_OK && !r.complete && !r.count && r.undecided == 2);
    shape = "";
    assert(query() == KILN_OK && r.complete && !r.count);
    auto data = nlohmann::json::parse(original);
    data["shape"]["halfSize"] = {{"x", -1}, {"y", 4}, {"z", 3}};
    data["orientation"] = {{"x", 0}, {"y", 0}, {"z", 1}, {"w", 1}};  // Y to -X
    auto measure = [&] {
        shape = data.dump();
        assert(kb::prop_geometry(5000, &hit, true) == KILN_OK);
        return hit.flags == KILN_BUILD_GEO_COLLIDER;
    };
    assert(measure() && hit.model_min[0] == 6 && hit.model_max[0] == 14 && hit.model_min[1] == 4);
    data["$type"] = "SphereColliderData";
    data["shape"] = 2.5;  // GameData flattens single scalar fields
    assert(measure() && hit.model_min[0] == 7.5 && hit.model_max[2] == 7.5);
    data["$type"] = "CapsuleColliderData";
    data["shape"] = {{"radius", 2}, {"length", -7}};
    assert(measure() && hit.model_min[0] == 8 && hit.model_max[0] == 19 && hit.model_max[1] == 7);
    data["$type"] = "CylinderColliderData";
    assert(measure() && hit.model_min[0] == 10 && hit.model_max[0] == 17 && hit.model_min[1] == 3);
    data["shape"]["radius"] = -1;
    assert(!measure() && hit.model_reason == KILN_BUILD_GEO_REASON_COLLIDER);
    data["shape"]["radius"] = 1e100;
    assert(!measure());
    data["shape"]["radius"] = 2;
    data["offset"]["x"] = 1e100;
    assert(!measure());
    data["offset"]["x"] = -490;
    data["orientation"]["w"] = 1e100;
    assert(!measure());
    data["orientation"]["w"] = 1;
    data["shape"]["length"] = -1e100;
    assert(!measure());
    data["shape"]["length"] = -7;
    data["enabled"] = false;
    assert(!measure());
    data["enabled"] = true;
    data["orientation"]["z"] = data["orientation"]["w"] = 0;
    assert(!measure());
    shape = original + std::string(5000, ' ') + "," + original;
    template_reads = 0;
    assert(query() == KILN_OK && r.complete && r.count == 1 && template_reads == 2);
    assert(!kpb::decode_collider(R"({"type":"keen::ecs::ColliderResourceComponent","value":{"colliders":[{"attachmentSlot":"Root","dataArray":[]},{}]}})").known);
    shape = original;
    child = true;
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && hit.parts == 2 &&
           hit.flags == KILN_BUILD_GEO_COLLIDER && hit.model_min[2] == -952);
    linked = true;
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && hit.parts == 3 &&
           hit.flags == KILN_BUILD_GEO_COLLIDER && hit.model_min[2] == -952);
    assert(query() == KILN_OK && r.complete && r.scanned == 1 && r.count == 1 && hit.parts == 3);
    linked = false;
    missing_pose = true;
    assert(query() == KILN_OK && !r.complete && !r.count && r.undecided == 1);
    missing_pose = child = false;
    // Shapes stay between calls, checked against the template's resource bytes. Both props share one template.
    assets.header = {sizeof assets, KILN_ASSETS_VERSION};
    assets.resource_data = [](const KilnAssetKey* key, const void** ptr, size_t* len) -> KilnResult {
        assert(key->type == 0x39768775u && (key->guid[0] == 2 || key->guid[0] == 3) && !key->part);  // keen::ecs::TemplateResource
        *ptr = served, *len = resource.size();
        return KILN_OK;
    };
    gd_at = served = resource.data();
    shape = original;
    auto reads_of = [&](double low) {  // one query: its hit starts at `low`; the collider JSON reads it made
        template_reads = 0;
        assert(query() == KILN_OK && r.complete && r.count == 1 && hit.model_min[0] == low);
        return template_reads;
    };
    assert(reads_of(9) == 1);
    assert(reads_of(9) == 0);  // the second call parses nothing
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && hit.model_min[0] == 9);
    assert(!template_reads);  // one prop's bounds use the same kept shapes
    // A data edit (and its revert) changes the resource: the next call reads the new shape.
    shape.replace(shape.find("-490"), 4, "-495");
    assert(reads_of(9) == 0);  // (kept: nothing in the resource changed)
    ++resource[10];
    assert(reads_of(4) == 1);
    assert(reads_of(4) == 0);
    shape = original;
    --resource[10];
    assert(reads_of(9) == 1);
    // An edit that waits lands inside find, before the bytes are compared.
    edit_in_find = true;
    assert(reads_of(8) == 1);
    assert(reads_of(8) == 0);
    // Data that changes while it is read is not kept: a later revert must not bring back the answer read mid-change.
    shape = original;
    ++resource[10];
    edit_in_read = true;
    assert(reads_of(7) == 1);
    edit_in_read = false;
    --resource[11];
    shape = original;
    assert(reads_of(9) == 1);
    assert(reads_of(9) == 0);
    // A new world drops every entry; an entry that moved is read again.
    ++session;
    assert(reads_of(9) == 1);
    gd_at = served = moved.data();
    assert(reads_of(9) == 1);
    assert(reads_of(9) == 0);
    gd_at = served = resource.data();
    assert(reads_of(9) == 1);
    // GameData no longer finds the template: unknown, never the kept shape.
    gd_missing = true;
    assert(query() == KILN_OK && !r.complete && !r.count && r.undecided == 2);
    gd_missing = false;
    // Without a resource at the address GameData reads (an override put later, or no kiln.assets) nothing is kept.
    ++resource[10];
    served = moved.data();
    assert(reads_of(9) == 1);
    assert(reads_of(9) == 1);
    served = nullptr;
    assert(reads_of(9) == 1);
    served = resource.data();
    assert(reads_of(9) == 1);
    assert(reads_of(9) == 0);
    // An unknown answer is never kept: it may become readable.
    shape += R"(,{"$type":"UnknownShape"})";
    ++resource[10];
    for (int call = 0; call < 2; ++call) {
        template_reads = 0;
        assert(query() == KILN_OK && !r.complete && r.undecided == 2 && template_reads == 1);
    }
    shape = original;
    assert(reads_of(9) == 1);
    gd_at = served = nullptr;
    // A body that reads but can't be placed (a secret bookshelf door hangs on slot Chest) is unknown only near itself.
    const auto transform_was = world.transform;
    world.transform = [](KilnEntity e, KilnTransform* t) -> KilnResult {
        if (e == 5001 && missing_pose) return KILN_ERR_NOT_FOUND;
        t->position = {e == 5000 ? root_x : leaf_x, 5, 5};
        t->rotation[3] = t->scale[0] = t->scale[1] = t->scale[2] = 1;
        if (e == 5001) t->scale[1] = leaf_scale;
        return KILN_OK;
    };
    uint8_t guid2[16]{2}, guid3[16]{3};
    // It reaches |offset| + |halfSize| = 2.02 m from its slot, and the slot may be 10 m from the part: 12.02 m in all.
    const std::string shelf_box = R"({"$type":"BoxColliderData","enabled":true,"offset":{"x":0,"y":1,"z":0},"orientation":{"x":0,"y":0,"z":0,"w":1},"shape":{"halfSize":{"x":0.6,"y":0.8,"z":0.2}}})";
    const std::string chest = R"([{"attachmentSlot":"Chest","dataArray":[)" + shelf_box + "]}]";
    const auto modes_of = [](const std::string& modes) {
        return kpb::decode_collider(R"({"type":"keen::ecs::ColliderResourceComponent","value":{"colliders":)" + modes + "}}");
    };
    const auto two = modes_of(R"([{"attachmentSlot":"Root","dataArray":[)" + shelf_box +
        R"(]},{"attachmentSlot":"Root","dataArray":[{"$type":"CapsuleColliderData","enabled":true,"offset":{"x":3,"y":0,"z":4},"orientation":{"x":0,"y":0,"z":0,"w":1},"shape":{"radius":0.5,"length":-2}}]}])");
    assert(!two.known && two.bounded && two.shapes.empty() && two.reach == 7.5);  // the furthest shape of all modes
    assert(!modes_of("[]").bounded && !modes_of(R"([{"attachmentSlot":"Chest","dataArray":[{}]}])").bounded);
    second = ModelCase::Missing;  // 5001 is another template
    shelf_id = kmr::fnv_guid(guid3);
    shelf_modes = chest;
    auto decided = [&](uint32_t hits) {
        assert(query() == KILN_OK && r.complete && !r.incomplete && !r.undecided && r.count == hits);
    };
    auto undecided = [&](uint32_t hits) {
        assert(query() == KILN_OK && !r.complete && r.incomplete == KILN_BUILD_OVERLAP_COLLIDER_UNKNOWN &&
               r.undecided == 1 && r.count == hits);
    };
    decided(1);  // the shelf at x = 1000: no match, and nothing undecided
    assert(r.scanned == 2 && hit.prop.entity == 5000);
    q.filter = KILN_BUILD_PROPS_ALL;  // Build.PlanSite's own query over a site
    q.max = {32, 16, 32};
    decided(1);
    q.filter = KILN_BUILD_PROPS_PLACED;
    q.max = {10, 10, 10};
    assert(kb::prop_geometry(5001, &hit, true) == KILN_OK && !hit.flags &&  // its own bounds stay unknown
           hit.model_reason == KILN_BUILD_GEO_REASON_COLLIDER);
    leaf_x = 22.1;
    decided(1);
    leaf_x = 22;
    undecided(1);
    leaf_x = 100;
    decided(1);
    for (float s : {10.f, -10.f, NAN}) {  // scaled until it reaches; a pose that is no pose
        leaf_scale = s;
        undecided(1);
    }
    leaf_scale = 1;
    missing_pose = true;
    undecided(1);
    missing_pose = false;
    shelf_modes = R"([{"attachmentSlot":"Root","dataArray":[]},{"attachmentSlot":"Root","dataArray":[)" + shelf_box + "]}]";
    decided(1);  // several modes bound the same way
    shelf_modes = R"([{"attachmentSlot":"Chest","dataArray":[{"$type":"UnknownShape"}]}])";
    leaf_x = 1000;
    undecided(1);  // a body that doesn't read stays unknown everywhere
    // A part is bounded from its own place, not its prop's.
    shelf_modes = chest;
    child = true;
    shape.replace(shape.find("-490"), 4, "0");  // the root's box stands at the root
    root_x = 15;  // near the query, its box outside it; the part far away
    decided(0);
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && !hit.flags && hit.parts == 2 &&
           hit.model_reason == KILN_BUILD_GEO_REASON_COLLIDER);
    root_x = 1000;
    leaf_x = 1000;
    decided(0);
    missing_pose = true;  // the part has no place to reach from: nothing about the far root rules it out
    undecided(0);
    missing_pose = false;
    leaf_x = 20;
    undecided(0);
    root_x = 5;  // the known root overlaps: still no match while a part may be anywhere in reach
    leaf_x = 1000;
    undecided(0);
    root_x = 15;
    leaf_x = 20;
    undecided(0);
    // The parts after a bounded one still count: here the bounded one is the root.
    shelf_id = kmr::fnv_guid(guid2);
    root_x = 1000;
    leaf_x = 1000;
    decided(0);
    leaf_x = 5;
    undecided(0);
    leaf_x = 1000;
    const auto readable = shape;
    shape = R"({"$type":"UnknownShape"})";
    undecided(0);  // a bounded root and a part with no bound
    shape = readable;
    // A bounded answer is kept like a known one, under the same byte check.
    gd_at = served = resource.data();
    ++session;
    template_reads = 0;
    decided(0);
    assert(template_reads == 2);
    template_reads = 0;
    decided(0);
    assert(!template_reads);
    ++resource[12];
    decided(0);
    assert(template_reads == 2);
    gd_at = served = nullptr;
    world.transform = transform_was;
    shelf_id = 0;
    shape = original;
    second = ModelCase::Shared;
    child = false;
    assert(query() == KILN_OK && r.complete && r.count == 1);
    // Capability reporting for collider & model rows across dedicated server, residency loss, missing gamedata, pending and host.
    caps_api.header = {sizeof caps_api, KILN_CAPS_VERSION};
    caps_api.report = [](KilnOwner, KilnStr name, uint32_t avail, uint32_t reason, KilnStr) -> KilnResult {
        reported_caps[std::string(kb::sv(name))] = {avail, reason};
        return KILN_OK;
    };
    kb::props_geometry_caps();
    assert((reported_caps["build.prop_collider_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    assert((reported_caps["build.props_overlap_collider"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    assert((reported_caps["build.prop_model_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE}));
    assert((reported_caps["build.props_overlap"] == std::pair<uint32_t, uint32_t>{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE}));
    qualified = false;
    kb::props_geometry_caps();
    assert((reported_caps["build.prop_collider_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    assert((reported_caps["build.props_overlap_collider"] == std::pair<uint32_t, uint32_t>{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING}));
    qualified = true;
    gd_on = false;
    kb::props_geometry_caps();
    assert((reported_caps["build.prop_collider_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING}));
    assert((reported_caps["build.props_overlap_collider"] == std::pair<uint32_t, uint32_t>{KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING}));
    gd_on = true;
    session = 0;
    kb::props_geometry_caps();
    assert((reported_caps["build.prop_collider_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_PENDING, KILN_CAP_REASON_SESSION}));
    assert((reported_caps["build.props_overlap_collider"] == std::pair<uint32_t, uint32_t>{KILN_CAP_PENDING, KILN_CAP_REASON_SESSION}));
    session = 1;
    side = KILN_SIDE_CLIENT;
    kb::props_geometry_caps();
    assert((reported_caps["build.prop_collider_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    assert((reported_caps["build.props_overlap_collider"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    assert((reported_caps["build.prop_model_bounds"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    assert((reported_caps["build.props_overlap"] == std::pair<uint32_t, uint32_t>{KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE}));
    q.extent = KILN_BUILD_EXTENT_MODEL;
    count = 0;
    side = KILN_SIDE_CLIENT;
    missing = true;
    assert(query() == KILN_OK && !r.complete);
    missing = false;
    qualified = false;
    assert(query() == KILN_OK && !r.complete);
    qualified = true;
    midstep = true;
    assert(query() == KILN_ERR_WRONG_THREAD);
    midstep = false;
    session = 0;
    assert(query() == KILN_ERR_UNAVAILABLE);
    session = 12;
    count = 3;
    assert(query() == KILN_OK && r.complete && r.count == 1);
    for (auto* flag : {&bad_count, &bad_size}) {
        *flag = true;
        assert(query() == KILN_ERR_UNAVAILABLE && !r.complete);
        *flag = false;
    }
    // The world reports an occupied record that spawn could not return.
    skipped_record = true;
    assert(query() == KILN_OK && !r.complete && (r.incomplete & KILN_BUILD_OVERLAP_PARTS) && r.count == 1);
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && !hit.flags && hit.model_reason == KILN_BUILD_GEO_REASON_PARTS);
    skipped_record = false;
    short_coverage = true;
    assert(query() == KILN_OK && !r.complete && (r.incomplete & KILN_BUILD_OVERLAP_UNPROVED) && r.count == 1);
    short_coverage = false;
    coverage_cells = KILN_QUERY_COVERAGE_MAX_CELLS + 1;
    assert(query() == KILN_OK && !r.complete && (r.incomplete & KILN_BUILD_OVERLAP_UNPROVED) && r.count == 1);
    coverage_cells = 1;
    ledger.header = {sizeof ledger, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    ledger.ready = [](char*, size_t) -> KilnResult { return KILN_OK; };
    ledger.current = [](KilnEntity e, uint32_t* inc) -> KilnResult { *inc = stamp[e - 5000]; return KILN_OK; };
    ledger.same = [](KilnEntity e, uint32_t inc) -> int32_t { return stamp[e - 5000] == inc; };
    ledger_on = child = true;
    assert(query() == KILN_OK && r.complete && hit.incarnation == 7);
    for (auto id : {5000u, 5001u}) {
        replaced = id;
        assert(kb::prop_geometry(5000, &hit) == KILN_OK && !hit.flags && !hit.incarnation &&
               hit.model_reason == KILN_BUILD_GEO_REASON_PARTS);
        assert(query() == KILN_OK && !r.complete && !r.count && r.undecided == 1);
        q.extent = KILN_BUILD_EXTENT_COLLIDER;
        assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && !hit.flags && !hit.incarnation &&
               hit.model_reason == KILN_BUILD_GEO_REASON_PARTS);
        assert(query() == KILN_OK && !r.complete && !r.count && r.undecided == 1);
        q.extent = KILN_BUILD_EXTENT_MODEL;
    }
    replaced = 0;
    ledger.current = [](KilnEntity, uint32_t*) -> KilnResult { return KILN_ECS_ERR_BUSY; };
    assert(query() == KILN_OK && !r.complete && !r.count && r.undecided == 1);
    ledger.current = [](KilnEntity, uint32_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    assert(query() == KILN_OK && r.complete && hit.incarnation == 0);
    ledger_on = child = false;
    assert(query() == KILN_OK && r.complete && r.count == 1 && hit.incarnation == 0);
    // Fresh session-placed props carry the placing player (1..1023) in record.parent until world reload.
    player_spawned = true;
    template_flags = KILN_TEMPLATE_FLAG_KNOWN;
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL) && hit.parts == 1 &&
           hit.model_min[0] == 1 && hit.model_max[0] == 999);
    assert(query() == KILN_OK && r.complete && r.scanned == 2 && r.count == 1 && hit.prop.entity == 5000);
    child = linked = true;
    assert(kb::prop_geometry(5000, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL) && hit.parts == 3 &&
           hit.model_max[1] == 27 && hit.model_max[2] == 38 && hit.model_min[2] == 5);
    assert(kb::prop_geometry(5000, &hit, true) == KILN_OK && hit.flags == KILN_BUILD_GEO_COLLIDER && hit.parts == 3 &&
           hit.model_min[2] == -952);
    assert(kb::prop_geometry(5001, &hit) == KILN_OK && (hit.flags & KILN_BUILD_GEO_MODEL) && hit.parts == 1);
    assert(query() == KILN_OK && r.complete && r.scanned == 1 && r.count == 1 && hit.prop.entity == 5000 && hit.parts == 3);
    // An unsaved (DoNotSave) entity with a player parent stays excluded as a player attachment without breaking scan completeness.
    template_flags = KILN_TEMPLATE_FLAG_KNOWN | KILN_TEMPLATE_FLAG_DO_NOT_SAVE;
    assert(kb::prop_geometry(5000, &hit) == KILN_ERR_INVALID_ARGUMENT);
    assert(kb::prop_geometry(5001, &hit) == KILN_ERR_INVALID_ARGUMENT);
    assert(query() == KILN_OK && r.complete && r.scanned == 0 && r.count == 0);
    player_spawned = child = linked = false;
    template_flags = 0;
    count = 9001;
    walks = transforms = reads = item_reads = resolves = 0;
    assert(query() == KILN_OK && r.complete && r.scanned == count && r.count == 1);
    assert(walks == 1 && reads == count && transforms == count && item_reads == count && resolves == 1);
    std::puts("prop bounds runtime: PASS");
}
