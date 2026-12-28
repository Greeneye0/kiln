// SPDX-License-Identifier: MIT
// Included in the renderer stand-in. Real layout, independent stores, game calls that check every received id.
namespace furniture {
using namespace kui::wview::content;
struct Models {
    Block scene{0xb00};
    Instance row[64]{};
    uint8_t generation[64]{};
    uint64_t live = 0;
    Address host = 0;
    Address address() { return host ? host : scene.at(); }
    Models() {
        scene.set(0x1b0, uintptr_t(row));
        scene.set(0x1b8, uint64_t(sizeof row));
        scene.set(0x1c8, uintptr_t(generation));
        scene.set(0x1d0, uint64_t(64));
        scene.set(0x208, uintptr_t(&live));
        scene.set(0x210, uint64_t(1));
    }
    Id add(unsigned i, Address model, double x) {
        live |= uint64_t(1) << i;
        row[i] = {};
        row[i].model = model;
        row[i].meshes = 1;
        row[i].transform.point[0] = fixed(x);
        row[i].transform.rotation[3] = 1;
        row[i].transform.scale[0] = row[i].transform.scale[1] = row[i].transform.scale[2] = 1;
        return uint32_t(++generation[i]) << 24 | i;
    }
    Instance& check_id(void* scene_, Id id) {
        CHECK(uintptr_t(scene_) == address());
        const auto i = Table::index(id);
        CHECK(i < 64 && (live >> i & 1) && id >> 24 == generation[i]);
        return row[i];
    }
};
Models* own;
Address replace_on_create;
unsigned created, removed, batches, dirty, moves, flags, zones, plants, refuse;
int64_t us, advance;
Clock clock_us{[] { return us; }, [](int64_t t) { return t / 1000.; }};
Id create(void* scene, const Guid* guid, const Transform* a) {
    CHECK(uintptr_t(scene) == own->address() && guid->low && guid->high);
    if (refuse && --refuse == 0) return 0;
    const auto i = std::countr_one(own->live);
    ++created;
    const Id id = own->add(i, guid->high, 0);
    own->row[i].transform = *a;
    if (replace_on_create) own->scene.set(0x1b0, std::exchange(replace_on_create, Address{}));
    us += advance;
    return id;
}
void remove(void* scene, const Span* ids) {
    ++batches;
    for (unsigned n = 0; n < ids->size; ++n) {
        const Id id = static_cast<const Id*>(ids->data)[n];
        own->check_id(scene, id);
        ++removed;
        own->live &= ~(uint64_t(1) << Table::index(id));
    }
}
void move(void* scene, const Span* ids, const Span* data, uint8_t cut) {
    CHECK(!cut && ids->size == 1 && data->size == 1);
    own->check_id(scene, *static_cast<const Id*>(ids->data)).transform = *static_cast<const Transform*>(data->data);
    ++moves;
}
void flag(void* scene, Id id, uint8_t value) { own->check_id(scene, id).flag = value; ++flags; }
void mark(void* scene, void* row, uint8_t mask) {
    CHECK(uintptr_t(scene) == own->address() && mask == 2 && row >= own->row && row < own->row + 64);
    ++dirty;
}
void model(Block& b, unsigned i) { b.set(0x18, Guid{i, b.at()}); }
struct Garden {
    Block loader{0x2060}, chunks{0x600}, cell{0x48}, pages{64}, entry{0x110}, build{32};
    uint64_t bits[2]{}, marks = 0;
    explicit Garden(Models& m, unsigned start) {
        m.scene.set(0xa90, loader.at());
        m.scene.set(0xa30, chunks.at());
        loader.set(0x10, m.scene.at());
        loader.set(0x20, cell.at());
        loader.set(0x28, uint32_t(1));
        loader.set(0x2c, uint32_t(1));
        loader.set(0x30, build.at());
        chunks.set(0x18, pages.at());
        chunks.set(0x20, uint64_t(1));
        chunks.set(0x550, uintptr_t(bits));
        chunks.set(0x558, uint64_t(128));
        chunks.set(0x568, uintptr_t(&marks));
        chunks.set(0x570, uint64_t(1));
        pages.set(8, entry.at());
        pages.set(16, uint64_t(1));
        cell.set(0x18, entry.at());
        cell.set(0x40, Id(1 << 16));
        entry.set(0, uint32_t(1));
        entry.set(0xe4, uint32_t(start));
        entry.set(0xe8, uint32_t(6));
        entry.set(0xf0, uint32_t(1));
    }
};
Garden* garden;
bool shorten_bits;
void boxes(void* scene, const Span* a, const Span* b) {
    CHECK(uintptr_t(scene) == own->address() && a->size <= 1 && !b->size);
    ++zones;
}
void set_plant(void* scene, Id id, uint32_t at, uint8_t on) {
    CHECK(uintptr_t(scene) == own->address() && id == 1 << 16 && at < 6);
    auto i = at + garden->entry.get<uint32_t>(0xe4);
    const auto mask = uint64_t(1) << (i % 64);
    CHECK(bool(garden->bits[i / 64] & mask) != bool(on));
    garden->bits[i / 64] ^= mask;
    ++plants;
    if (std::exchange(shorten_bits, false)) garden->chunks.set(0x558, uint64_t(1));
}
void run() {
    // Exercise both directions of heap repair, dense swaps, and the last representable slot.
    auto all = std::make_unique<Objects>();
    for (unsigned i = 0; i != capacity; ++i) all->add({(1u << 24) | i, 0, {}}, (i * 17) % capacity);
    for (unsigned i = 0; i < capacity; i += 3) {
        auto& entry = all->shown[i];
        entry.distance = capacity - entry.distance;
        all->repair(all->rank[i], i);
    }
    for (unsigned i = 0; i < 1000; ++i) all->erase((i * 37) % all->shown.size());
    double prev = capacity;
    while (!all->shown.empty()) {
        const auto i = all->order[0];
        CHECK(all->rank[i] == 0 && all->has(all->shown[i].twin.source) && all->shown[i].distance <= prev);
        prev = all->shown[i].distance;
        all->erase(i);
    }
    all.reset();
    Models a, b;
    own = &b;
    Garden x(a, 63), y(b, 1);
    garden = &y;
    x.bits[0] = uint64_t(1) << 63;
    x.bits[1] = 5;
    Block chair(128), table(128);
    model(chair, 1);
    model(table, 2);
    a.add(0, chair.at(), 50);
    a.add(4, table.at(), 1);
    a.add(9, chair.at(), 10);
    a.add(2, table.at(), 2);
    a.row[2].pieces = 1;
    a.add(6, table.at(), 0);
    a.row[6].group = 123;
    a.add(11, chair.at(), 161);
    a.row[4].colour[0] = 72;
    a.row[4].flag = 1;
    Options opt{0, 2, 96, 24, 160, 120};
    Shot shot{};
    Sync sync;
    sync.calls = {create, remove, move, flag, mark, boxes, set_plant};
    sync.objects = std::make_unique<Objects>();
    sync.plants = std::make_unique<Plants>();
    const auto draw = [&](uint64_t now) {
        Instance before[64];
        std::memcpy(before, a.row, sizeof before);
        CHECK(sync.update(g_mem, clock_us, now, a.scene.at(), b.scene.at(), shot, opt));
        CHECK(!std::memcmp(before, a.row, sizeof before));
    };
    Table table_check{};
    a.scene.set(0x1b8, uint64_t(sizeof a.row - 1));
    CHECK(!table_check.load(g_mem, a.scene.at()));
    a.scene.set(0x1b8, uint64_t(sizeof a.row));
    a.scene.set(0x210, uint64_t(0));
    CHECK(!table_check.load(g_mem, a.scene.at()));
    a.scene.set(0x210, uint64_t(1));
    advance = 300;
    draw(1);
    CHECK(created == 1 && sync.cost.objects.shown == 1 && sync.cost.objects.waiting == 2);
    CHECK(b.row[0].model == table.at() && b.row[0].colour[0] == 72 && dirty == 1 && flags == 1);
    CHECK(sync.cost.objects.reasons & KILN_RENDER_VIEW_CLOTH);
    advance = 0;
    draw(2);
    CHECK(created == 2 && sync.cost.objects.shown == 2 && b.row[1].transform.point[0] == fixed(10));
    CHECK(plants == 3 && y.bits[0] == 22 && x.bits[1] == 5 && zones == 1);
    draw(3);
    CHECK(created == 2 && !moves && !removed && dirty == 1 && flags == 1 && plants == 3);
    a.row[4].transform.point[0] = fixed(3);
    a.row[4].tint[15] = 42;
    x.loader.set(0x38, uint64_t(1));
    x.bits[1] = 1;
    draw(501);
    CHECK(zones == 1 && plants == 3);  // the first sweep finished at 2 ms
    draw(502);
    CHECK(moves == 1 && dirty == 2 && b.row[0].tint[15] == 42 && zones == 2 && plants == 4);
    a.row[4].model = chair.at();
    draw(502);
    CHECK(removed == 1 && created == 3);
    a.add(4, table.at(), 4);
    draw(503);
    CHECK(removed == 2 && created == 4 && b.row[0].model == table.at());
    a.live &= ~(uint64_t(1) << 4);
    draw(504);
    CHECK(removed == 3 && created == 5);
    x.loader.set(0x38, uint64_t(257));
    draw(1002);
    CHECK(zones == 2 && sync.cost.plants.failed);
    x.loader.set(0x38, uint64_t(0));
    x.loader.set(0x28, uint32_t(2));
    draw(1502);
    CHECK(sync.cost.plants.failed);
    x.loader.set(0x28, UINT32_MAX);
    x.loader.set(0x2c, UINT32_MAX);
    draw(2002);
    CHECK(sync.cost.plants.failed);
    x.loader.set(0x28, uint32_t(1));
    x.loader.set(0x2c, uint32_t(1));
    x.entry.set(0, uint32_t(2));
    draw(2502);
    CHECK(sync.cost.plants.omitted == 1 && plants == 4 && zones == 3);
    x.entry.set(0, uint32_t(1));
    x.entry.set(0xe4, UINT32_MAX);
    draw(3002);
    CHECK(sync.cost.plants.omitted == 1);
    x.entry.set(0xe4, uint32_t(63));
    y.chunks.set(0x570, uint64_t(0));
    x.bits[0] = x.bits[1] = 0;
    draw(3502);
    CHECK(plants == 4 && (sync.cost.plants.reasons & KILN_RENDER_VIEW_INVALID));
    y.chunks.set(0x570, uint64_t(1));
    y.bits[0] = 22;
    const auto before = plants;
    shorten_bits = true;
    draw(4002);
    CHECK(plants == before + 1 && (sync.cost.plants.reasons & KILN_RENDER_VIEW_INVALID));
    y.chunks.set(0x558, uint64_t(128));
    draw(4502);
    CHECK(!y.bits[0] && sync.cost.plants.shown == 1);
    // A non-plant chunk with a matching low byte must never receive a visibility change.
    y.entry.set(0xf0, uint32_t(257));
    x.bits[0] = uint64_t(1) << 63;
    draw(5002);
    CHECK(!y.bits[0] && sync.cost.plants.omitted == 1);
    y.entry.set(0xf0, uint32_t(1));
    a.scene.set(0x1d0, uint64_t(0));
    draw(3100);
    CHECK(removed == created && !b.live);
    a.scene.set(0x1d0, uint64_t(64));
    draw(3101);
    CHECK(b.live);
    const auto old_batches = batches;
    CHECK(std::popcount(b.live) == 2);
    opt.omit = KILN_RENDER_VIEW_NO_OBJECTS;
    draw(3102);
    CHECK(batches == old_batches + 1);
    CHECK(!b.live && created == removed);
    opt.omit = 0;
    draw(3103);
    CHECK(b.live);
    // A replacement model table at the same scene must never receive the old handles.
    const auto kept = b.live;
    b.scene.set(0x1b0, uintptr_t(a.row));
    CHECK(!sync.update(g_mem, clock_us, 3104, a.scene.at(), b.scene.at(), shot, opt));
    CHECK(!sync.finish(g_mem, b.scene.at()) && b.live == kept);
    b.scene.set(0x1b0, uintptr_t(b.row));
    CHECK(sync.finish(g_mem, b.scene.at()) && sync.finish(g_mem, b.scene.at()) && created == removed);
    CHECK(!sync.update(g_mem, clock_us, 3104, a.scene.at(), a.scene.at(), shot, opt));
    // Lowering the limit keeps the nearest object. Crossing the admission radius alone keeps it too.
    a.live = 0;
    a.add(4, table.at(), 1);
    a.row[4].colour[0] = 72;
    a.row[4].flag = 1;
    a.add(5, chair.at(), 2);
    opt.objects = 2;
    draw(5000);
    opt.objects = 1;
    sync.objects->cursor = 0;  // the nearest record is first, and must survive this trim
    const unsigned kept_count = created;
    draw(5001);
    CHECK(created == kept_count && std::popcount(b.live) == 1 && sync.objects->has(4));
    a.live &= ~(uint64_t(1) << 5);
    a.row[4].transform.point[0] = fixed(161);
    draw(5002);
    CHECK(sync.objects->has(4) && created == kept_count);
    a.row[4].transform.point[0] = fixed(181);
    draw(5003);
    CHECK(!b.live);
    a.row[4].transform.point[0] = fixed(1);
    draw(5004);
    CHECK(std::popcount(b.live) == 1);
    b.row[0].pieces = 1;
    const auto previous = removed;
    draw(5005);
    CHECK(removed == previous + 1 && (!b.live || !b.row[0].pieces));
    CHECK(sync.finish(g_mem, b.scene.at()));
    // A call replacing the table must not be followed by writes through the old address.
    replace_on_create = uintptr_t(a.row);
    const unsigned marks = dirty, switches = flags;
    CHECK(!sync.update(g_mem, clock_us, 3105, a.scene.at(), b.scene.at(), shot, opt));
    CHECK(dirty == marks && flags == switches && !b.row[0].colour[0]);
    b.scene.set(0x1b0, uintptr_t(b.row));
    removed += std::popcount(b.live);  // the scene destructor owns the unverified allocation
    b.live = 0;
}
}  // namespace furniture
