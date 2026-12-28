// SPDX-License-Identifier: MIT
// A pair of paged skeleton pools for second_view_glue_test.cpp, with deliberate mid-group failures.
namespace furniture {
struct Rig {
    Block page{64}, entries{4 * 0x98}, joints{16 * 48};
    Models& models;
    explicit Rig(Models& model) : models(model) {
        models.scene.set(0x3c0, page.at());
        models.scene.set(0x3c8, uint64_t(1));
        models.scene.set(0x3e8, uint64_t(2));
        models.scene.set(0x3f8, uint64_t(3));
        models.scene.set(0x8c0, joints.at());
        models.scene.set(0x8c8, uint64_t(16));
        page.set(8, entries.at());
        page.set(16, uint64_t(4));
        for (unsigned i = 0; i != 4; ++i) entries.set(i * 0x98, uint32_t(0x80000000));
    }
    Pose pose(unsigned i) { return entries.get<Pose>(i * 0x98 + 8); }
    void put(unsigned i, const Pose& p) { entries.set(i * 0x98 + 8, p); }
    Id add(unsigned i, Address skeleton, unsigned first, unsigned count, Address model, double at, uint32_t generation = 1) {
        const Id id = generation << 16 | i;
        entries.set(i * 0x98, generation);
        Pose p{};
        p.skeleton = skeleton;
        p.count = 4;
        p.start = 4 * i;
        p.allocation = i + 1;
        if (count) p.first = uintptr_t(models.row + first);
        put(i, p);
        for (unsigned j = first; j < first + count; ++j) {
            models.add(j, model, at);
            models.row[j].group = id;
            if (j != first) models.row[j - 1].next = uintptr_t(models.row + j);
        }
        return id;
    }
};
Rig* target;
unsigned made, destroyed, posed, bind_limit = 64;
double expected_x;
int64_t pose_cost;
bool break_cloth;
Address move_locals;
Id new_group(void* scene, const Guid* guid) {
    CHECK(uintptr_t(scene) == own->address());
    own->scene.set(0x3c0, target->page.at());
    own->scene.set(0x3c8, uint64_t(1));
    own->scene.set(0x8c0, target->joints.at());
    for (unsigned i = 0; i < 4; ++i) {
        if (!(target->entries.get<Id>(i * 0x98) >> 31)) continue;
        return target->add(i, guid->high, 0, 0, 0, 0, ++made);
    }
    return 0;
}
void bind(void* scene, const Span* batch, Id id) {
    auto p = target->pose(id & 65535);
    for (unsigned i = 0; i < batch->size && i < bind_limit; ++i) {
        auto& x = own->check_id(scene, static_cast<const Id*>(batch->data)[i]);
        CHECK(!x.group);
        x.group = id;
        if (!i) p.first = uintptr_t(&x);
        if (break_cloth) x.pieces = 1;
    }
    target->put(id & 65535, p);
    if (move_locals) own->scene.set(0x8c0, std::exchange(move_locals, Address{}));
}
void destroy(void* scene, Id id) {
    CHECK(uintptr_t(scene) == own->address() && target->entries.get<Id>((id & 65535) * 0x98) == id >> 16);
    for (auto bits = own->live; bits; bits &= bits - 1) CHECK(own->row[std::countr_zero(bits)].group != id);
    target->entries.set((id & 65535) * 0x98, uint32_t(0x80000000));
    ++destroyed;
}
void submit(void* scene, Id id, const Span* joints) {
    CHECK(uintptr_t(scene) == own->address() && joints->size == 4);
    auto p = target->pose(id & 65535);
    CHECK(p.first && reinterpret_cast<Instance*>(p.first)->transform.point[0] == fixed(expected_x));
    std::memcpy(reinterpret_cast<void*>(target->joints.at(p.start * 48)), joints->data, joints->size * 48);
    ++posed;
    us += pose_cost;
}
void actors() {
    Models a, b;
    own = &b;
    Rig src(a), dst(b);
    target = &dst;
    Block body(128), skeleton(64);
    model(body, 77);
    skeleton.set(0, Guid{8, skeleton.at()});
    Sync sync;
    sync.calls = {create, remove, move, flag, mark, nullptr, nullptr, new_group, bind, submit, destroy};
    sync.actors = std::make_unique<Actors>();
    Options opt{0, 256, 1, 24, 160, 120};
    Shot shot{};
    uint64_t now = 500;
    auto draw = [&] {
        const auto live = a.live;
        Instance before[64];
        std::memcpy(before, a.row, sizeof before);
        CHECK(sync.update(g_mem, clock_us, now, a.scene.at(), b.scene.at(), shot, opt));
        CHECK(live == a.live && !std::memcmp(before, a.row, sizeof before));
    };
    auto clear = [&] {
        CHECK(sync.finish(g_mem, b.scene.at()));
        CHECK(!b.live && created == removed && made == destroyed);
    };
    auto current = [&] { return sync.current(g_mem, clock_us, a.scene.at(), b.scene.at()); };
    src.add(0, skeleton.at(), 0, 2, body.at(), 55);
    src.add(2, skeleton.at(), 3, 2, body.at(), 2);
    a.row[3].visibility[0] = 99;
    src.joints.set(8 * 48, 78u);
    expected_x = 2;
    // An empty scene allocates its first page with its first group.
    b.scene.set(0x3c0, Address{});
    b.scene.set(0x3c8, uint64_t{});
    b.scene.set(0x8c0, Address{});
    draw();
    CHECK(posed == 1 && b.live == 3 && sync.cost.actors.shown == 1 && sync.cost.actors.waiting == 1);
    CHECK(!b.row[0].visibility[0] && current() && dst.joints.get<unsigned>(0) == 78);
    // The joint storage can still be readable after the group's destination allocation changed.
    const auto submitted = dst.pose(0);
    auto moved = submitted;
    ++moved.allocation;
    dst.put(0, moved);
    CHECK(!current());
    moved = submitted;
    moved.start = 4;
    dst.put(0, moved);
    CHECK(!current());
    dst.put(0, submitted);
    CHECK(current());
    model(body, 78);
    CHECK(!current());
    model(body, 77);
    a.row[3].meshes = 0;
    CHECK(!current());
    a.row[3].meshes = 1;
    skeleton.set(0, Guid{9, skeleton.at()});
    CHECK(!current());
    skeleton.set(0, Guid{8, skeleton.at()});
    CHECK(current());
    expected_x = 3;
    a.row[3].transform.point[0] = fixed(3);
    src.joints.set(8 * 48, 81u);
    draw();
    CHECK(posed == 2 && dst.joints.get<unsigned>(0) == 81);
    src.entries.set(2 * 0x98, 0x80000001u);
    CHECK(!current());
    src.entries.set(0, 0x80000001u);
    draw();
    CHECK(!b.live && sync.cost.actors.removed == 1);
    clear();
    // A recycled slot with the same skeleton. First admit at 120 m, retain to 140 m.
    src.add(2, skeleton.at(), 3, 1, body.at(), 120, 2);
    expected_x = 120;
    draw();
    CHECK(current() && b.live);
    a.row[3].transform.point[0] = fixed(140);
    expected_x = 140;
    draw();
    CHECK(b.live);
    a.row[3].transform.point[0] = fixed(141);
    draw();
    CHECK(!b.live);
    clear();
    expected_x = 5;
    src.add(2, skeleton.at(), 3, 25, body.at(), 5, 3);
    draw();
    CHECK(!b.live && sync.cost.actors.reasons & KILN_RENDER_VIEW_PARTS);
    opt.parts = 25;
    draw();
    CHECK(std::popcount(b.live) == 25);
    clear();
    opt.parts = 24;
    src.add(2, skeleton.at(), 3, 24, body.at(), 5, 4);
    draw();
    CHECK(std::popcount(b.live) == 24);
    clear();
    a.row[3].next = uintptr_t(a.row + 3);
    draw();
    CHECK(!b.live && sync.cost.actors.failed);
    src.add(2, skeleton.at(), 3, 3, body.at(), 5, 5);
    a.row[4].meshes = 0;
    draw();
    CHECK(!b.live);
    a.row[4].meshes = 1;
    for (bind_limit = 0; bind_limit < 3; ++bind_limit) {
        draw();
        CHECK(!b.live && made == destroyed);
    }
    bind_limit = 64;
    for (unsigned i = 1; i <= 3; ++i) {
        refuse = i;
        draw();
        CHECK(!b.live && made == destroyed);
    }
    // Defer a preflight that ran out of time, leaving the candidate first in the queue.
    sync.actors->q.radius = opt.actor_range;
    sync.actors->q.ready = true;
    sync.actors->q.push({25., 5u << 16 | 2u});
    slow_read_once = uintptr_t(&a.row[4]);
    draw();
    CHECK(!slow_read_once && !b.live && sync.cost.actors.waiting == 1 && sync.actors->q.ready);
    advance = 301;
    draw();
    CHECK(std::popcount(b.live) == 3 && sync.cost.actors.shown == 1);
    clear();
    advance = 0;
    break_cloth = true;
    draw();
    CHECK(!b.live && sync.cost.actors.reasons & KILN_RENDER_VIEW_CLOTH);
    const unsigned attempts = made;
    break_cloth = false;
    draw();
    CHECK(made == attempts);
    src.add(2, skeleton.at(), 3, 3, body.at(), 5, 6);
    draw();
    CHECK(b.live);
    b.row[0].pieces = 1;
    CHECK(!current());
    draw();
    CHECK(!b.live && sync.cost.actors.reasons & KILN_RENDER_VIEW_CLOTH);
    src.add(2, skeleton.at(), 3, 3, body.at(), 5, 7);
    draw();
    CHECK(b.live);
    auto p = src.pose(2);
    ++p.count;
    src.put(2, p);
    CHECK(!current());
    draw();
    CHECK(!b.live);
    p.count = 4;
    p.allocation = 0;
    src.put(2, p);
    draw();
    CHECK(!b.live);
    p.allocation = 1;
    src.put(2, p);
    src.page.set(16, uint64_t(5));
    draw();
    CHECK(!b.live);
    src.page.set(16, uint64_t(4));
    // The span fits in address space, but the last joint is outside the actual allocation.
    a.scene.set(0x8c8, uint64_t(11));
    draw();
    CHECK(!b.live && !sync.cost.actors.shown);
    clear();
    a.scene.set(0x8c8, uint64_t(16));
    move_locals = src.joints.at();
    const auto prior = posed;
    draw();
    CHECK(posed == prior && !b.live && made == destroyed);
    b.scene.set(0x8c0, dst.joints.at());
    clear();
    a.scene.set(0x3c8, uint64_t(257));
    draw();
    CHECK(!b.live);
    a.scene.set(0x3c8, uint64_t(1));
    opt.omit = KILN_RENDER_VIEW_NO_SELF;
    draw();
    CHECK(!b.live && sync.cost.actors.reasons & KILN_RENDER_VIEW_LOCAL);
    // The actual player handle, independent of the original camera's fade.
    static KilnClientApi client{};
    client.header.size = sizeof client;
    client.state = [](KilnClientState* state) -> KilnResult {
        state->local_player = 42;
        state->generation = 9;
        return KILN_OK;
    };
    static KilnTypesApi types{};
    static int component, field;
    types.header.size = sizeof types;
    types.type_by_name = [](KilnStr key) -> const KilnType* {
        CHECK(std::string_view(key.ptr, key.len) == "keen::ecs::AnimationGraphComponent2");
        return reinterpret_cast<const KilnType*>(&component);
    };
    types.type_info = [](const KilnType* type, KilnTypeInfo* info) -> KilnResult {
        const bool outer = type == reinterpret_cast<const KilnType*>(&component);
        info->kind = outer ? KILN_TYPE_STRUCT : KILN_TYPE_U32;
        info->type_size = outer ? 12 : 4;
        info->field_count = outer ? 1 : 0;
        return KILN_OK;
    };
    types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    types.type_field = [](const KilnType*, uint32_t, KilnTypeField* f) -> KilnResult {
        f->name = {"renderPoseHandle", 16};
        f->type = reinterpret_cast<const KilnType*>(&field);
        f->offset = 8;
        return KILN_OK;
    };
    static KilnWorldApi world{};
    static unsigned snapshots;
    world.header.size = sizeof world;
    world.component_hash = [](KilnStr key) -> uint32_t {
        CHECK(std::string_view(key.ptr, key.len) == "AnimationGraphComponent2");
        return 123;
    };
    world.entity_open = [](KilnOwner owner, uint64_t epoch, uint32_t kind, uint64_t, KilnEntity id, KilnObjectRef*) -> KilnResult {
        CHECK(owner == g_mod && epoch == owner && kind == KILN_WORLD_CLIENT && id == 42);
        return KILN_OK;
    };
    world.ecs_snapshot = [](KilnOwner owner, const KilnObjectRef*, uint32_t hash, void* out, uint32_t room, uint32_t* n) -> KilnResult {
        CHECK(owner == g_mod && hash == 123 && room >= 12);
        ++snapshots;
        const Id id = 7u << 16 | 2u;
        *n = 12;
        std::memcpy(static_cast<uint8_t*>(out) + 8, &id, sizeof id);
        return KILN_OK;
    };
    KilnApi api{};
    api.service = [](KilnStr key, uint32_t) -> const void* {
        const std::string_view name(key.ptr, key.len);
        if (name == KILN_CLIENT_SERVICE) return &client;
        if (name == KILN_TYPES_SERVICE) return &types;
        if (name == KILN_WORLD_SERVICE) return &world;
        return nullptr;
    };
    sync.owner = g_mod;
    sync.services = &api;
    draw();
    CHECK(!b.live && sync.cost.actors.reasons == KILN_RENDER_VIEW_LOCAL);
    draw();
    CHECK(snapshots == 1 && !b.live && sync.cost.actors.reasons == KILN_RENDER_VIEW_LOCAL);
    opt.omit = 0;
    draw();
    CHECK(b.live);
    opt.omit = KILN_RENDER_VIEW_NO_ACTORS;
    draw();
    clear();

    // Posing one group consumes the slice. Rotate without dropping or partly updating its neighbour.
    opt.omit = 0;
    opt.actors = 2;
    src.add(0, skeleton.at(), 0, 1, body.at(), 5, 3);  // equal distance, lower handle comes first
    // A single expensive pose cannot take the entire allowance forever and prevent all new admissions.
    pose_cost = 301;
    draw();
    CHECK(sync.cost.actors.shown == 1);
    for (unsigned i = 0; i < 5 && sync.cost.actors.shown != 2; ++i) draw();
    CHECK(sync.cost.actors.shown == 2 && b.row[0].group == dst.entries.get<Id>(0) * 65536u);
    pose_cost = 0;
    draw();
    const auto allocated = made, freed = destroyed;
    src.joints.set(0, 311u);
    src.joints.set(8 * 48, 411u);
    pose_cost = 301;
    draw();
    CHECK(sync.cost.actors.shown == 2 && sync.cost.actors.waiting && !sync.cost.actors.removed && current());
    draw();
    CHECK(made == allocated && destroyed == freed && dst.joints.get<unsigned>(0) == 311 &&
          dst.joints.get<unsigned>(4 * 48) == 411 && current());
    // A stale pose is never kept forever when every refresh takes the whole allowance.
    now += 501;
    draw();
    CHECK(sync.cost.actors.shown == 1 && sync.cost.actors.removed == 1 &&
          (sync.cost.actors.reasons & KILN_RENDER_VIEW_POSE));
    pose_cost = 0;
    draw();
    CHECK(sync.cost.actors.shown == 2);
    pose_cost = 301;
    // Even a deferred group must lose bad cloth before the game's next simulation.
    b.row[1].pieces = 1;
    draw();
    CHECK(sync.cost.actors.shown == 1 && sync.cost.actors.reasons & KILN_RENDER_VIEW_CLOTH);
    pose_cost = 0;
    clear();

    // A persistent last-minute mismatch cannot cancel landscape drawings indefinitely.
    opt.actors = 1;
    for (unsigned i = 0; i < 3; ++i) {
        draw();
        auto original = src.pose(0);
        auto moved = original;
        ++moved.allocation;
        src.put(0, moved);
        CHECK(!current());
        src.put(0, original);
    }
    draw();
    CHECK(!b.live && current() && (sync.cost.actors.reasons & KILN_RENDER_VIEW_POSE));
    now += 1001;
    draw();
    CHECK(b.live && current());
    // An unreadable cloth entry is not proof that a simulation is missing forever.
    Address simulation = skeleton.at();
    b.row[0].pieces = 1;
    b.row[0].cloth = uintptr_t(&simulation);
    fail_read_once = uintptr_t(&simulation);
    draw();
    draw();
    CHECK(!fail_read_once && b.live && current());
    clear();

    // A new page can present the same generation as a former group. It never inherits ownership.
    src.add(0, skeleton.at(), 0, 1, body.at(), 5, 11);
    draw();
    CHECK(b.live && current());
    Block other = dst.entries;
    dst.page.set(8, other.at());
    const auto prior_destroys = destroyed;
    CHECK(!current());
    CHECK(!sync.finish(g_mem, b.scene.at()) && destroyed == prior_destroys);
    dst.page.set(8, dst.entries.at());
    // The caller is retiring the scene. The fake destructor reclaims any unverified allocations.
    removed += std::popcount(b.live);
    destroyed += (destroyed == prior_destroys);
    b.live = 0;
}
}  // namespace furniture
