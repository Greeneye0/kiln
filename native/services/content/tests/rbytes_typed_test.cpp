// SPDX-License-Identifier: MIT
// rbytes::member_typed (registry/model_bytes.cpp, dev.32 J1d), the registry views' read of a member: over hand-made bytes and
// types on the host, a list of variants (a template's components) reads as objects with each element's qualified type ("$type"),
// a component of one scalar as the object of its member (never the scalar), an empty variant as null, a kind selected by the
// walker's "[<type>#k]" and one list element as their objects (object reads), a leaf as itself; rbytes::member's own output
// (the registry's reads) is unchanged. No game, no Wine.
#include "../gamedata_walk.cpp"
#include "../registry/model_bytes.cpp"
#include "../registry/view_snapshot.h"

#include <cstdio>
#include <map>
#include <stdexcept>
#include <unordered_map>

namespace kc {
void logf(int, const char*, ...) {}
size_t g_read_bytes = 0;
uintptr_t g_unreadable = 0;
size_t g_reads = 0;  // guarded reads of the game's bytes (Codex R3-03: a read over its budget stops reading)
bool rd(uintptr_t address, void* out, size_t n) {
    g_read_bytes += n;
    ++g_reads;
    if (g_unreadable >= address && g_unreadable - address < n) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
std::string read_blob_string(uintptr_t address) {
    int32_t relative = 0;
    uint32_t length = 0;
    if (!rdv(address, relative) || !rdv(address + 4, length) || !relative || !length || length > 512) return {};
    std::string text(length, 0);
    return rd(address + relative, text.data(), length) ? text : std::string{};
}
std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}
bool guid_parse(const std::string&, uint8_t[16]) { return false; }
std::string ref_text(const uint8_t[16]) { return "none"; }
// refl.cpp's decode, for the leaves this test has (whole numbers, floats)
KilnContentValue decode(const Field& f, const uint8_t* b) {
    KilnContentValue v{};
    v.type = f.vt;
    if (f.vt == KILN_CV_FLOAT) {
        float x = 0;
        std::memcpy(&x, b, 4);
        v.f = x;
    } else if (f.vt == KILN_CV_INT) {
        uint64_t u = 0;
        std::memcpy(&u, b, f.bytes);
        v.i = static_cast<int64_t>(u), v.f = static_cast<double>(u);
    }
    return v;
}
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
namespace gd {
std::map<uint32_t, const TType*> g_types;  // the test's reflection, by hash
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    for (const TField& f : fields)
        if (lower(f.name) == lower(n)) return &f;
    return nullptr;
}
const TType* type_hash(uint32_t h) {
    const auto it = g_types.find(h);
    return it == g_types.end() ? nullptr : it->second;
}
const TType* type_named(const std::string& n) {
    for (const auto& [_, t] : g_types)
        if (t->name == n) return t;
    return nullptr;
}
constexpr uint32_t kTestImpactProgram = 0x104;
std::array<uint8_t, 26> g_program{};
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* out) {
    if (type != kTestImpactProgram) return false;
    out->assign(1, {});
    return true;
}
uintptr_t res_data(const uint8_t[16], uint32_t type, uint64_t* len) {
    if (type != kTestImpactProgram) return 0;
    if (len) *len = g_program.size();
    return reinterpret_cast<uintptr_t>(g_program.data());
}
// resource_read.h's blocks of Kiln's config adds (gamedata_packs.cpp keeps the real ones): here one block and the header it was
// made for, as config_add_bytes answers for them (gd_variant_slots_test checks the real one after a real config add)
uintptr_t g_block = 0, g_block_header = 0;
size_t g_block_size = 0;
bool config_add_bytes(uintptr_t begin, size_t size, uintptr_t address, size_t count) {
    if (!g_block || address < g_block || address - g_block > g_block_size || count > g_block_size - (address - g_block)) return false;
    return g_block_header >= begin && g_block_header - begin <= size && 8 <= size - (g_block_header - begin);
}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc::gd;
using json = nlohmann::json;
int checks = 0;
// the condition first, then the message (it shows the value the condition read)
#define CHECK(cond, why)                                         \
    do {                                                         \
        const bool ok_ = (cond);                                 \
        if (!ok_) throw std::runtime_error(std::string(why));    \
        ++checks;                                                \
    } while (0)

// Types: TemplateResource {components BlobArray<BlobVariant<Component>> +0, shape BlobVariant<Component> +8, levels BlobArray<Level>
// +20} (28 B); LifeTime {lifeTime f32} (a component of one scalar), Level {current u32, max u32}.
TType f32, u32, component, life, level, var, list_var, list_level, tmpl;
uintptr_t rec(const TType& t) { return reinterpret_cast<uintptr_t>(&t); }
void types() {
    f32.name = f32.brief = "float", f32.kind = K_F32, f32.size = 4;
    u32.name = u32.brief = "uint32", u32.kind = K_U32, u32.size = 4;
    component.name = "keen::ecs::Component", component.brief = "Component", component.kind = K_STRUCT, component.size = 0, component.hash = 0x100;
    life.name = "keen::ecs::LifeTime", life.brief = "LifeTime", life.kind = K_STRUCT, life.size = 4, life.hash = 0x101, life.inner_rec = rec(component);
    life.fields = {{"lifeTime", rec(f32), 0}};
    level.name = "keen::ecs::Level", level.brief = "Level", level.kind = K_STRUCT, level.size = 8, level.hash = 0x102, level.inner_rec = rec(component);
    level.fields = {{"current", rec(u32), 0}, {"max", rec(u32), 4}};
    var.name = var.brief = "keen::BlobVariant<keen::ecs::Component>", var.kind = K_BLOBVAR, var.size = 12, var.inner_rec = rec(component);
    list_var.name = list_var.brief = "keen::BlobArray<keen::BlobVariant<keen::ecs::Component>>", list_var.kind = K_BLOBARRAY, list_var.size = 8,
    list_var.inner_rec = rec(var);
    list_level.name = list_level.brief = "keen::BlobArray<keen::ecs::Level>", list_level.kind = K_BLOBARRAY, list_level.size = 8,
    list_level.inner_rec = rec(level);
    tmpl.name = "keen::ecs::TemplateResource", tmpl.brief = "TemplateResource", tmpl.kind = K_STRUCT, tmpl.size = 28, tmpl.hash = 0x39768775;
    tmpl.fields = {{"components", rec(list_var), 0}, {"shape", rec(var), 8}, {"levels", rec(list_level), 20}};
    for (const TType* t : {&component, &life, &level, &tmpl}) g_types[t->hash] = t;
}

// A template whose levels are n Levels (current i, max 1000 + i), its components none, its shape empty.
std::vector<uint8_t> long_levels(uint32_t n) {
    std::vector<uint8_t> b(64 + static_cast<size_t>(n) * 8, 0);
    const auto u = [&](size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); };
    const int32_t rel = 64 - 20;
    std::memcpy(b.data() + 20, &rel, 4), u(24, n);
    for (uint32_t i = 0; i < n; ++i) u(64 + i * 8, i), u(68 + i * 8, 1000 + i);
    return b;
}

// A template's bytes: three components (LifeTime 5, Level 7/9, an empty variant), its shape a LifeTime 1.5.
std::vector<uint8_t> bytes() {
    std::vector<uint8_t> b(256, 0);
    const auto put = [&](size_t at, const void* v, size_t n) { std::memcpy(b.data() + at, v, n); };
    const auto u = [&](size_t at, uint32_t v) { put(at, &v, 4); };
    const auto i = [&](size_t at, int32_t v) { put(at, &v, 4); };
    const auto f = [&](size_t at, float v) { put(at, &v, 4); };
    i(0, 64 - 0), u(4, 3);                      // components: 3 variants at 64
    u(64, 0x101), i(68, 128 - 68), u(72, 4);    // [0] LifeTime at 128
    u(76, 0x102), i(80, 140 - 80), u(84, 8);    // [1] Level at 140
    u(88, 0), i(92, 0), u(96, 0);               // [2] empty
    f(128, 5.0f), u(140, 7), u(144, 9);
    u(8, 0x101), i(12, 160 - 12), u(16, 4);     // shape: LifeTime at 160
    f(160, 1.5f);
    i(20, 192 - 20), u(24, 2);                  // levels: two Level at 192
    u(192, 7), u(196, 9), u(200, 1), u(204, 2);
    return b;
}
// A small column in a large resource. The streaming reader must walk the borrowed source through guarded reads,
// release the store for conversion and stop at the first value the caller refuses.
void snapshot_tests() {
    using namespace kc::registry::views;
    auto resource = long_levels(2000);
    resource.resize(8u << 20);
    struct TestMutex {
        bool held = false;
        void lock() {
            CHECK(!held, "store lock was held across conversion");
            held = true;
        }
        void unlock() { held = false; }
    } store;
    std::string why;
    json out;
    bool listed = false;
    const auto borrow = [&](std::string*) { return ResourceSpan{resource.data(), resource.size()}; };
    const auto column = [&](const kc::rbytes::Node& root, const kc::rbytes::Each& emit, json*, bool*, std::string* err,
                            kc::rbytes::Budget* guard) {
        CHECK(root.begin == reinterpret_cast<uintptr_t>(resource.data()), "snapshot copied the entire 8 MiB resource before reading one value");
        return kc::rbytes::column(root, "levels", "max", emit, err, guard);
    };
    size_t handed = 0;
    const kc::rbytes::Each stop = [&](json&& x) {
        std::lock_guard writer(store);
        CHECK(!kc::gd::ResourceReadScope::bounded() && x == 1000, "converter must see one owned value outside the source's read scope");
        ++handed;
        return false;
    };
    kc::g_read_bytes = 0;
    CHECK(stream_resource(store, borrow, tmpl.name, column, stop, &out, &listed, &why, nullptr) == StreamResult::Failed &&
              handed == 1 && why.empty() && kc::g_read_bytes <= 24,
          "a small refused prefix must not read the rest of the resource");

    // A same-address edit during conversion invalidates even a stopped prefix, without committing
    // the decode guard. Restore the data and prove that an exact-fit decode guard still succeeds.
    resource = long_levels(2);
    Budget limit{8};
    out = "untouched";
    const Each rewrite = [&](json&& x) {
        const std::lock_guard writer(store);
        CHECK(x == 1000, "the first conversion saw the old pack value");
        const uint32_t new_max = 2000;
        std::memcpy(resource.data() + 68, &new_max, sizeof new_max);
        return false;
    };
    CHECK(stream_resource(store, borrow, tmpl.name, column, rewrite, &out, &listed, &why, &limit) == StreamResult::Changed &&
              limit.left == 8 && !limit.over && out == "untouched",
          "an edit cannot publish a stopped stale prefix or commit its guard");
    json got = json::array();
    const Each keep = [&](json&& x) {
        CHECK(!store.held && !kc::gd::ResourceReadScope::bounded(), "conversion inherited the store or read scope");
        got.push_back(std::move(x));
        return true;
    };
    CHECK(stream_resource(store, borrow, tmpl.name, column, keep, &out, &listed, &why, &limit) == StreamResult::Ok &&
              got == json::array({2000, 1001}) && limit.left == 0 && !limit.over,
          "the coherent updated column fits the original guard exactly");
    limit = Budget{7};
    got.clear();
    CHECK(stream_resource(store, borrow, tmpl.name, column, keep, &out, &listed, &why, &limit) == StreamResult::Failed &&
              got == json::array({2000}) && limit.over,
          "the coherent column uses its original guard and stops when its next value would exceed it");

    got.clear();
    const Each interleave = [&](json&& x) {
        const std::lock_guard writer(store);
        if (got.empty()) {
            const uint32_t new_max = 3000;
            std::memcpy(resource.data() + 68, &new_max, sizeof new_max);
            std::memcpy(resource.data() + 76, &new_max, sizeof new_max);
        }
        got.push_back(std::move(x));
        return true;
    };
    out = "untouched";
    CHECK(stream_resource(store, borrow, tmpl.name, column, interleave, &out, &listed, &why, nullptr) == StreamResult::Changed &&
              got == json::array({2000, 3000}) && out == "untouched",
          "a complete walk spanning an edit must not certify its mixed output");
    got.clear();
    CHECK(stream_resource(store, borrow, tmpl.name, column, keep, &out, &listed, &why, nullptr) == StreamResult::Ok &&
              got == json::array({3000, 3000}),
          "a fresh attempt must certify the complete edited result");

    // review of Codex R5-08: a store lock that counts its takers (StoreMutex::acquisitions). A stream that no other taker of
    // the lock came between is one snapshot, as the copy made under the lock was (every writer of the store holds it): its
    // values are not walked again under one long hold. A taker in between (a writer, or a conversion's own read of the
    // store) still has them verified together.
    struct CountedMutex {
        bool held = false;
        uint64_t taken = 0;
        void lock() {
            CHECK(!held, "store lock was held across conversion");
            held = true;
            ++taken;
        }
        void unlock() { held = false; }
        uint64_t acquisitions() const { return taken; }
    } counted;
    resource = long_levels(2000);
    got.clear();
    kc::g_read_bytes = 0;
    CHECK(stream_resource(store, borrow, tmpl.name, column, keep, &out, &listed, &why, nullptr) == StreamResult::Ok && got.size() == 2000,
          "a lock that does not count its takers: the column is verified");
    const size_t verified_bytes = kc::g_read_bytes;
    got.clear();
    kc::g_read_bytes = 0;
    CHECK(stream_resource(counted, borrow, tmpl.name, column, keep, &out, &listed, &why, nullptr) == StreamResult::Ok && got.size() == 2000 &&
              got.back() == 2999 && kc::g_read_bytes * 2 == verified_bytes,
          "a stream nobody else locked the store between walks its values once");
    const Each locked_read = [&](json&& x) {
        const std::lock_guard reader(counted);
        got.push_back(std::move(x));
        return true;
    };
    got.clear();
    kc::g_read_bytes = 0;
    CHECK(stream_resource(counted, borrow, tmpl.name, column, locked_read, &out, &listed, &why, nullptr) == StreamResult::Ok &&
              got.size() == 2000 && kc::g_read_bytes == verified_bytes,
          "a taker of the lock between the holds (no edit): verified, and it holds");
    const Each locked_edit = [&](json&& x) {
        const std::lock_guard writer(counted);
        if (got.empty()) {
            const uint32_t new_max = 3000;
            std::memcpy(resource.data() + 68, &new_max, sizeof new_max);
        }
        got.push_back(std::move(x));
        return true;
    };
    got.clear();
    out = "untouched";
    CHECK(stream_resource(counted, borrow, tmpl.name, column, locked_edit, &out, &listed, &why, nullptr) == StreamResult::Changed &&
              out == "untouched",
          "a writer between the holds: verified, and the mixed column is not certified");
    resource = long_levels(2);

    // Moving the backing allocation must stop before the old decoder can touch the old cursor.
    size_t reads_before_move = 0;
    const Each move = [&](json&&) {
        const std::lock_guard writer(store);
        reads_before_move = kc::g_reads;
        auto replacement = long_levels(2);
        resource.swap(replacement);
        return true;
    };
    CHECK(stream_resource(store, borrow, tmpl.name, column, move, &out, &listed, &why, nullptr) == StreamResult::Changed &&
              kc::g_reads == reads_before_move,
          "a relocated resource must not resume the old cursor");

    // A whole byte list must let the first converted byte stop the guarded reader. Also check a
    // scalar fallback in that resource cannot follow its BlobString beyond the borrowed extent.
    TType u8, bytes_type, string_type, byte_resource;
    u8.kind = K_U8, u8.size = 1;
    bytes_type.kind = K_BLOBARRAY, bytes_type.size = 8, bytes_type.inner_rec = rec(u8);
    string_type.kind = K_BLOBSTRING, string_type.size = 8;
    byte_resource.kind = K_STRUCT, byte_resource.size = 16, byte_resource.name = "test::ByteResource", byte_resource.hash = 0x103;
    byte_resource.fields = {{"bytes", rec(bytes_type), 0}, {"label", rec(string_type), 8}};
    g_types[byte_resource.hash] = &byte_resource;
    constexpr uint32_t byte_count = 65536;
    constexpr uint32_t span_size = 16 + byte_count;
    resource.assign(span_size + 6, 0);
    const auto word = [&](size_t off, uint32_t n) { std::memcpy(resource.data() + off, &n, sizeof n); };
    word(0, 16);
    word(4, byte_count);
    word(8, span_size - 8);
    word(12, 6);
    std::memcpy(resource.data() + span_size, "secret", 6);
    const auto borrow_bytes = [&](std::string*) { return ResourceSpan{resource.data(), span_size}; };
    std::string path = "bytes";
    const auto elements = [&](const kc::rbytes::Node& root, const Each& emit, json* value, bool* is_list, std::string* err, Budget* guard) {
        return kc::rbytes::elements(root, path, emit, value, is_list, err, guard);
    };
    handed = 0;
    kc::g_read_bytes = 0;
    const Each stop_byte = [&](json&& x) {
        CHECK(!store.held && x == 0, "the byte must be owned and converted outside the store lock");
        ++handed;
        return false;
    };
    CHECK(stream_resource(store, borrow_bytes, byte_resource.name, elements, stop_byte, &out, &listed, &why, nullptr) ==
              StreamResult::Failed && handed == 1 && kc::g_read_bytes <= 18,
          "a byte-list stop must leave all later bytes untouched");
    got.clear();
    kc::g_unreadable = reinterpret_cast<uintptr_t>(resource.data() + 17);
    CHECK(stream_resource(store, borrow_bytes, byte_resource.name, elements, keep, &out, &listed, &why, nullptr) ==
              StreamResult::Failed && !listed && got == json::array({0}) && why == "bytes is not readable",
          "an unreadable byte must fail the stream without publishing a partial list");
    kc::g_unreadable = 0;
    path = "label";
    kc::g_read_bytes = 0;
    CHECK(stream_resource(store, borrow_bytes, byte_resource.name, elements, keep, &out, &listed, &why, nullptr) ==
              StreamResult::Ok && !listed && out == "" && kc::g_read_bytes == 8,
          "a string with an out-of-span payload must not read beyond the resource");
    // Resolve a name inside a bounded read while the independent config vocabulary is cold.
    TType variables, variable, program;
    variable.name = "keen::ImpactVariable", variable.kind = K_STRUCT, variable.size = 12, variable.hash = 0x105;
    variable.fields = {{"dbgName", rec(string_type), 0}, {"configId", rec(u32), 8}};
    variables.kind = K_BLOBARRAY, variables.size = 8, variables.inner_rec = rec(variable);
    program.name = "keen::ImpactProgram", program.kind = K_STRUCT, program.size = 8, program.hash = kTestImpactProgram;
    program.fields = {{"dataLayout", rec(variables), 0}};
    g_types[variable.hash] = &variable;
    g_types[program.hash] = &program;
    const auto program_word = [](size_t off, uint32_t n) { std::memcpy(g_program.data() + off, &n, sizeof n); };
    program_word(0, 8);
    program_word(4, 1);
    program_word(8, 12);
    program_word(12, 6);
    program_word(16, 0x12345678);
    std::memcpy(g_program.data() + 20, "Radius", 6);
    const auto resolve_config = [&](const kc::rbytes::Node& root, const Each& emit, json* value, bool* is_list, std::string* err, Budget* guard) {
        CHECK(config_ids("Radius") == std::vector<uint32_t>{0x12345678}, "bounded walk must not interfere with independent config discovery");
        return elements(root, emit, value, is_list, err, guard);
    };
    CHECK(stream_resource(store, borrow_bytes, byte_resource.name, resolve_config, keep, &out, &listed, &why, nullptr) ==
              StreamResult::Ok && out == "",
          "the reflected walk must restore its resource bound after config discovery");
    g_types.erase(program.hash);
    g_types.erase(variable.hash);
    g_types.erase(byte_resource.hash);
}
// A pack's config add moves a list out of its resource into a block of Kiln's (gamedata_packs.cpp add_config), and the game reads
// the moved list. A registry view reads it there too, streamed (stream_resource's bound) or not (the node's span); a block made for
// another resource's header stays out of reach, and so does memory Kiln did not make
void config_add_tests() {
    using namespace kc::registry::views;
    // one buffer: the resource (a template, its levels list at +20) in its first 256 bytes, Kiln's block (two Levels) at +384
    std::vector<uint8_t> buf(512, 0);
    {
        const std::vector<uint8_t> b = bytes();
        std::memcpy(buf.data(), b.data(), b.size());
    }
    const uintptr_t base = reinterpret_cast<uintptr_t>(buf.data());
    const auto u = [&](size_t at, uint32_t v) { std::memcpy(buf.data() + at, &v, 4); };
    const auto i = [&](size_t at, int32_t v) { std::memcpy(buf.data() + at, &v, 4); };
    i(20, 384 - 20), u(24, 3);  // the levels header now names three Levels in the block
    u(384, 7), u(388, 9), u(392, 1), u(396, 2), u(400, 40), u(404, 41);
    struct NoMutex {
        void lock() {}
        void unlock() {}
    } store;
    std::string why;
    json out, got = json::array();
    bool listed = false;
    const auto borrow = [&](std::string*) { return ResourceSpan{buf.data(), 256}; };
    const auto column = [&](const kc::rbytes::Node& root, const kc::rbytes::Each& emit, json*, bool*, std::string* err, kc::rbytes::Budget* guard) {
        return kc::rbytes::column(root, "levels", "max", emit, err, guard);
    };
    const kc::rbytes::Each keep = [&](json&& x) { got.push_back(std::move(x)); return true; };
    kc::rbytes::Node root;
    CHECK(kc::rbytes::root(buf.data(), 256, "keen::ecs::TemplateResource", &root, &why), "the root: " + why);
    json j;
    for (const int made : {0, 1, 2}) {  // none of Kiln's; Kiln's, for this resource's levels header; Kiln's, for another resource's
        kc::gd::g_block = made ? base + 384 : 0, kc::gd::g_block_size = 24, kc::gd::g_block_header = made == 1 ? base + 20 : base + 300;
        const bool readable = made == 1;
        const std::string how = made == 0 ? " (memory Kiln did not make)" : made == 1 ? " (Kiln's block for this header)" : " (Kiln's block for another resource)";
        got = json::array();
        const StreamResult r = stream_resource(store, borrow, tmpl.name, column, keep, &out, &listed, &why, nullptr);
        CHECK(readable ? r == StreamResult::Ok && got == json::parse("[9, 2, 41]") : r == StreamResult::Failed && got.empty() && why.find("outside the resource") != std::string::npos,
              "a streamed column of a moved list" + how + ": " + got.dump() + " " + why);
        CHECK(readable ? kc::rbytes::column(root, "levels", "current", &j, &why) && j == json::parse("[7, 1, 40]")
                       : !kc::rbytes::column(root, "levels", "current", &j, &why) && why.find("outside the resource") != std::string::npos,
              "a column of a moved list" + how + ": " + j.dump() + " " + why);
        CHECK(kc::rbytes::member_typed(root, "levels", &j, &why) && (readable ? j.is_array() && j.size() == 3 && j[2].value("max", 0) == 41 : j.is_null()),
              "a moved list read whole" + how + ": " + j.dump());
        size_t offset = 0, size = 0;
        CHECK(!kc::rbytes::span(root, "levels[0]", &offset, &size, &why), "an offset into the resource's bytes is never one in Kiln's block" + how);
    }
    kc::gd::g_block = kc::gd::g_block_header = 0, kc::gd::g_block_size = 0;
}
}  // namespace

int main() {
    types();
    std::vector<uint8_t> b = bytes();
    kc::rbytes::Node root;
    std::string why;
    try {
        snapshot_tests();
        config_add_tests();
        CHECK(kc::rbytes::root(b.data(), b.size(), "keen::ecs::TemplateResource", &root, &why), "the root: " + why);
        json j;
        CHECK(kc::rbytes::member_typed(root, "components", &j, &why), "components: " + why);
        CHECK(j == json::parse(R"([{"$type": "keen::ecs::LifeTime", "lifeTime": 5.0}, {"$type": "keen::ecs::Level", "current": 7, "max": 9}, null])"),
              "a list of variants: each element with its type, a component of one scalar an object, an empty variant null: " + j.dump());
        bool ok = kc::rbytes::member_typed(root, "shape", &j, &why, true);
        CHECK(ok && j == json::parse(R"({"$type": "keen::ecs::LifeTime", "lifeTime": 1.5})"), "one member holding a variant, object read: " + j.dump());
        ok = kc::rbytes::member_typed(root, "", &j, &why);
        CHECK(ok && j["shape"] == json::parse(R"({"$type": "keen::ecs::LifeTime", "lifeTime": 1.5})"), "the same member inside the resource: " + j.dump());
        CHECK(kc::rbytes::member_typed(root, "components[keen::ecs::Level#0]", &j, &why, true) &&
                  j == json::parse(R"({"$type": "keen::ecs::Level", "current": 7, "max": 9})"),
              "a kind by the walker's selector, as an object: " + j.dump());
        CHECK(kc::rbytes::member_typed(root, "components[keen::ecs::LifeTime#0]", &j, &why, true) &&
                  j == json::parse(R"({"$type": "keen::ecs::LifeTime", "lifeTime": 5.0})"),
              "a kind of one scalar, as an object (never the scalar): " + j.dump());
        CHECK(kc::rbytes::member_typed(root, "components[1]", &j, &why, true) && j.value("$type", "") == "keen::ecs::Level", "one element by index: " + j.dump());
        CHECK(kc::rbytes::member_typed(root, "components[keen::ecs::LifeTime#0].lifeTime", &j, &why) && j == json(5.0), "a leaf through a kind: " + j.dump());
        CHECK(kc::rbytes::member_typed(root, "components[keen::ecs::Level#0].max", &j, &why, true) && j == json(9), "a leaf, object read: " + j.dump());
        CHECK(!kc::rbytes::member_typed(root, "components[keen::ecs::LifeTime#1]", &j, &why) && !why.empty(), "no second LifeTime: " + why);
        CHECK(kc::rbytes::member_typed(root, "", &j, &why, true) && j.value("$type", "") == "keen::ecs::TemplateResource" && j["components"].size() == 3,
              "the whole resource: " + j.dump());
        // the registry's own reads are unchanged: rbytes::member gives what it gave before dev.32 J1d
        CHECK(kc::rbytes::member(root, "components[keen::ecs::LifeTime#0]", &j, &why) && j == json(5.0),
              "member reads a component of one scalar as the scalar, as before: " + j.dump());
        CHECK(kc::rbytes::member(root, "components[keen::ecs::Level#0]", &j, &why) && j == json::parse(R"({"current": 7, "max": 9})"),
              "member reads a component without its type, as before: " + j.dump());
        CHECK(kc::rbytes::member(root, "components", &j, &why) && j.dump().find("keen::ecs::") == std::string::npos,
              "member's list of variants is the walker's dump, as before: " + j.dump());
        // fix-views-perf: a column, one member of every element of a list, each as the list read whole holds it; "$type" each variant
        // element's type (null for an empty one); an element without the member null; not a list refused
        CHECK(kc::rbytes::column(root, "levels", "max", &j, &why) && j == json::parse("[9, 2]"), "a member of every element: " + j.dump());
        CHECK(kc::rbytes::column(root, "levels", "", &j, &why) && j == json::parse(R"([{"current": 7, "max": 9}, {"current": 1, "max": 2}])"),
              "every element whole: " + j.dump());
        json list;
        CHECK(kc::rbytes::member_typed(root, "levels", &list, &why) && kc::rbytes::column(root, "levels", "current", &j, &why) &&
                  j.size() == 2 && j[0] == list[0]["current"] && j[1] == list[1]["current"],
              "as the list read whole: " + list.dump());
        CHECK(kc::rbytes::column(root, "components", "$type", &j, &why) && j == json::parse(R"(["keen::ecs::LifeTime", "keen::ecs::Level", null])"),
              "each variant element's type: " + j.dump());
        CHECK(kc::rbytes::member_typed(root, "components", &list, &why) && kc::rbytes::column(root, "components", "", &j, &why) && j == list,
              "every variant element whole, as the list read whole: " + j.dump());
        CHECK(kc::rbytes::column(root, "components", "lifeTime", &j, &why) && j == json::parse("[5.0, null, null]"),
              "an element without the member is null: " + j.dump());
        CHECK(kc::rbytes::column(root, "levels", "nope", &j, &why) && j == json::parse("[null, null]"), "no such member: " + j.dump());
        CHECK(!kc::rbytes::column(root, "shape", "lifeTime", &j, &why) && why.find("is not a list") != std::string::npos, "not a list: " + why);
        CHECK(!kc::rbytes::column(root, "nope", "", &j, &why) && !why.empty(), "no such list: " + why);

        // Codex R3-03: a read given a budget (what a batch's answer has left) charges each value's compact text as it is made, a list's
        // commas before its first element, and stops at the value that goes over: false, over, nothing given, the rest never read
        std::vector<uint8_t> lb = long_levels(2000);
        kc::rbytes::Node lr;
        CHECK(kc::rbytes::root(lb.data(), lb.size(), "keen::ecs::TemplateResource", &lr, &why), "the long root: " + why);
        json kept = json::parse("[1]");
        kc::g_reads = 0;
        kc::rbytes::Budget small{2100};  // the commas fit (2,001 bytes), a hundred values do not
        CHECK(!kc::rbytes::column(lr, "levels", "max", &kept, &why, &small) && small.over && small.left == 0 && kept == json::parse("[1]") &&
                  why.find("more than the answer may still take") != std::string::npos,
              "a column over its budget: refused, nothing given: " + why);
        const size_t stopped = kc::g_reads;
        CHECK(stopped > 25 && stopped < 40, "and its read stopped at the value that went over (the 25th): " + std::to_string(stopped) + " reads for 2000 values");
        kc::g_reads = 0;
        kc::rbytes::Budget tiny{100};
        CHECK(!kc::rbytes::column(lr, "levels", "max", &kept, &why, &tiny) && tiny.over && kc::g_reads + 25 == stopped,
              "a column whose commas alone go over: no element read, only the list's place: " + std::to_string(kc::g_reads) + " reads");
        kc::g_reads = 0;
        kc::rbytes::Budget whole{3000};
        CHECK(!kc::rbytes::member_typed(lr, "levels", &kept, &why, false, &whole) && whole.over && kc::g_reads < 300 && kept == json::parse("[1]"),
              "a list read whole over its budget: stopped early: " + std::to_string(kc::g_reads) + " reads");
        kc::rbytes::Budget room;
        CHECK(kc::rbytes::column(lr, "levels", "max", &j, &why, &room) && j.size() == 2000 && room.left == SIZE_MAX - j.dump().size() && !room.over,
              "a column within its budget: charged its text exactly: " + std::to_string(SIZE_MAX - room.left) + " for " + std::to_string(j.dump().size()));
        room = {};
        CHECK(kc::rbytes::member_typed(lr, "levels", &j, &why, false, &room) && j.size() == 2000 && room.left == SIZE_MAX - j.dump().size(),
              "a list of structs read whole, charged exactly: " + std::to_string(SIZE_MAX - room.left) + " for " + std::to_string(j.dump().size()));
        room = {};
        CHECK(kc::rbytes::member_typed(root, "components", &list, &why, false, &room) && SIZE_MAX - room.left <= list.dump().size() &&
                  SIZE_MAX - room.left >= list.dump().size() - 4,
              "variants and floats: at most their text (a float's shortest digits): " + std::to_string(SIZE_MAX - room.left) + " for " + list.dump());
        kc::rbytes::Budget res{50};
        CHECK(!kc::rbytes::member(lr, "", &kept, &why, &res) && res.over && kept == json::parse("[1]"), "the whole resource over its budget: " + why);

        // Codex R4-02: the streaming reads hand each value over as it is made, the same values as the list read whole, and stop when
        // the caller says so (a batch: at the value whose Kiln text goes over), never reading the rest
        json got = json::array();
        const kc::rbytes::Each keep = [&got](json&& v) {
            got.push_back(std::move(v));
            return true;
        };
        CHECK(kc::rbytes::column(root, "levels", "max", keep, &why) && got == json::parse("[9, 2]"), "a streamed column: " + got.dump());
        got = json::array();
        CHECK(kc::rbytes::column(root, "components", "$type", keep, &why) && got == json::parse(R"(["keen::ecs::LifeTime", "keen::ecs::Level", null])"),
              "a streamed column of kinds: " + got.dump());
        bool listed = false;
        json other;
        for (const char* path : {"components", "levels"}) {
            got = json::array();
            CHECK(kc::rbytes::elements(root, path, keep, &other, &listed, &why) && listed && kc::rbytes::member_typed(root, path, &list, &why) && got == list,
                  std::string("a list read one element at a time, as the list read whole: ") + path + " " + got.dump());
        }
        CHECK(kc::rbytes::elements(root, "shape", keep, &other, &listed, &why) && !listed && kc::rbytes::member_typed(root, "shape", &j, &why) && other == j,
              "no list: the member as member_typed reads it: " + other.dump());
        CHECK(!kc::rbytes::elements(root, "nope", keep, &other, &listed, &why) && !listed && !why.empty(), "nothing there: " + why);
        size_t handed = 0;
        const kc::rbytes::Each stop = [&handed](json&&) { return ++handed < 10; };
        kc::g_reads = 0;
        CHECK(!kc::rbytes::elements(lr, "levels", stop, &other, &listed, &why) && why.empty() && handed == 10 && kc::g_reads < 40,
              "stopped by its caller at the 10th element: " + std::to_string(kc::g_reads) + " reads for 2000 elements");
        handed = 0, kc::g_reads = 0;
        CHECK(!kc::rbytes::column(lr, "levels", "max", stop, &why) && why.empty() && handed == 10 && kc::g_reads < 40,
              "a column stopped by its caller: " + std::to_string(kc::g_reads) + " reads");
        kc::rbytes::Budget guard{300};  // the values' text in all, no brackets: about 30 elements of {"current":i,"max":1000+i}
        CHECK(!kc::rbytes::elements(lr, "levels", keep, &other, &listed, &why, &guard) && guard.over && why.find("more than") != std::string::npos,
              "a streamed list over its guard: " + why);
        // the kinds a member holds, from the variants' tags: an empty variant none, a single variant member its own
        std::unordered_map<std::string, uint32_t> held;
        CHECK(kc::rbytes::kinds(root, "components", &held, &why) && held.size() == 2 && held["keen::ecs::LifeTime"] == 1 && held["keen::ecs::Level"] == 1,
              "the kinds of a list of variants: " + why);
        CHECK(kc::rbytes::kinds(root, "shape", &held, &why) && held.size() == 1 && held.count("keen::ecs::LifeTime"), "one variant member's kind: " + why);
        CHECK(!kc::rbytes::kinds(root, "levels", &held, &why) && why.find("not a list of kinds") != std::string::npos, "a list of structs: " + why);
        CHECK(!kc::rbytes::kinds(root, "nope", &held, &why) && !why.empty(), "nothing there: " + why);
    } catch (const std::exception& e) {
        std::printf("rbytes-typed-test: FAIL %s (after %d checks)\n", e.what(), checks);
        return 1;
    }
    std::printf("rbytes-typed-test: %d checks passed\n", checks);
}
