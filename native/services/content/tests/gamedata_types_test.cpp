// SPDX-License-Identifier: MIT
// kiln.content gamedata_types.cpp: lock-free TField::type(), TType::inner(), TType::resolved(), type_hash(),
// type_named(), and type_at() over hand-made reflection records, including late-loaded types, zero hash, cyclic
// bitmask/struct safety, and concurrent discovery/reads under ThreadSanitizer. No game, no Wine.
#include "../gamedata_types.cpp"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace kc {

Engine E{};
const KilnApi* g_api = nullptr;

namespace {

std::mutex g_hash_map_mu;
std::unordered_map<uint32_t, uintptr_t> g_hash_map;

std::atomic<uintptr_t> g_fail_rec{0};
std::atomic<uintptr_t> g_gate_rec{0};
std::mutex g_gate_mu;
std::condition_variable g_gate_cv;
bool g_gate_entered = false;
bool g_gate_release = false;

void register_type_hash(uint32_t h, uintptr_t rec) {
    std::lock_guard lk(g_hash_map_mu);
    g_hash_map[h] = rec;
}

}  // namespace

bool rd(uintptr_t address, void* out, size_t n) {
    if (!address) return false;
    const uintptr_t fail = g_fail_rec.load(std::memory_order_acquire);
    if (fail && address >= fail && address < fail + 0x80) return false;
    const uintptr_t gate = g_gate_rec.load(std::memory_order_acquire);
    if (gate && address >= gate && address < gate + 0x80) {
        std::unique_lock lk(g_gate_mu);
        if (!g_gate_entered) {
            g_gate_entered = true;
            g_gate_cv.notify_all();
            g_gate_cv.wait_for(lk, std::chrono::seconds(3), [] { return g_gate_release; });
        }
    }
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}

std::string read_text(uintptr_t ptr, uint64_t len) {
    if (!ptr || !len || len > 512) return {};
    return std::string(reinterpret_cast<const char*>(ptr), static_cast<size_t>(len));
}

uintptr_t type_by_hash(uint32_t hash) {
    std::lock_guard lk(g_hash_map_mu);
    auto it = g_hash_map.find(hash);
    return it == g_hash_map.end() ? 0 : it->second;
}

uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}

std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}

}  // namespace kc

namespace {

using namespace kc;
using namespace kc::gd;

int g_checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++g_checks;
}

// Hand-made reflection memory laid out at Engine E's exact offsets.
struct FakeRefl {
    std::deque<std::string> strings;
    std::deque<std::vector<uint8_t>> records;
    std::deque<std::vector<uint8_t>> tables;

    template <class T>
    static void put(std::vector<uint8_t>& buf, size_t off, T v) {
        std::memcpy(buf.data() + off, &v, sizeof(v));
    }

    struct FieldDef {
        std::string name;
        uintptr_t type_rec;
        uint64_t offset;
    };

    struct EnumDef {
        std::string name;
        uint64_t value;
    };

    uintptr_t make_type(const std::string& qname, uint32_t kind, uint32_t size, uintptr_t inner_rec = 0,
                        const std::vector<FieldDef>& fields = {}, const std::vector<EnumDef>& enums = {},
                        bool use_explicit_hash = false, uint32_t explicit_hash = 0, bool register_hash = true) {
        strings.push_back(qname);
        const std::string& qs = strings.back();
        const uint32_t hash = use_explicit_hash ? explicit_hash : fnv1a(qs);

        uintptr_t fields_ptr = 0;
        uint32_t count = 0;
        if (!fields.empty()) {
            count = static_cast<uint32_t>(fields.size());
            tables.emplace_back(static_cast<size_t>(E.field_stride) * fields.size(), 0);
            auto& tbl = tables.back();
            for (size_t i = 0; i < fields.size(); ++i) {
                strings.push_back(fields[i].name);
                const std::string& fs = strings.back();
                const size_t base = i * static_cast<size_t>(E.field_stride);
                put<uintptr_t>(tbl, base + 0, reinterpret_cast<uintptr_t>(fs.data()));
                put<uint64_t>(tbl, base + 8, fs.size());
                put<uintptr_t>(tbl, base + static_cast<size_t>(E.field_type), fields[i].type_rec);
                put<uint64_t>(tbl, base + static_cast<size_t>(E.field_offset), fields[i].offset);
            }
            fields_ptr = reinterpret_cast<uintptr_t>(tbl.data());
        }

        uintptr_t enums_ptr = 0;
        if (!enums.empty()) {
            count = static_cast<uint32_t>(enums.size());
            tables.emplace_back(static_cast<size_t>(E.enum_stride) * enums.size(), 0);
            auto& tbl = tables.back();
            for (size_t i = 0; i < enums.size(); ++i) {
                strings.push_back(enums[i].name);
                const std::string& es = strings.back();
                const size_t base = i * static_cast<size_t>(E.enum_stride);
                put<uintptr_t>(tbl, base + 0, reinterpret_cast<uintptr_t>(es.data()));
                put<uint64_t>(tbl, base + 8, es.size());
                put<uint64_t>(tbl, base + static_cast<size_t>(E.enum_value), enums[i].value);
            }
            enums_ptr = reinterpret_cast<uintptr_t>(tbl.data());
        }

        records.emplace_back(0x80, 0);
        auto& rec = records.back();
        put<uintptr_t>(rec, static_cast<size_t>(E.type_qname), reinterpret_cast<uintptr_t>(qs.data()));
        put<uint64_t>(rec, static_cast<size_t>(E.type_qname) + 8, qs.size());
        put<uintptr_t>(rec, static_cast<size_t>(E.type_inner), inner_rec);
        put<uint32_t>(rec, static_cast<size_t>(E.type_size), size);
        put<uint32_t>(rec, static_cast<size_t>(E.type_count), count);
        put<uint32_t>(rec, static_cast<size_t>(E.type_kind), kind);
        put<uint32_t>(rec, static_cast<size_t>(E.type_hash), hash);
        put<uintptr_t>(rec, static_cast<size_t>(E.type_fields), fields_ptr);
        put<uintptr_t>(rec, static_cast<size_t>(E.type_enums), enums_ptr);

        const uintptr_t addr = reinterpret_cast<uintptr_t>(rec.data());
        if (register_hash) register_type_hash(hash, addr);
        return addr;
    }

    void patch_inner(uintptr_t rec_addr, uintptr_t inner_rec) {
        std::memcpy(reinterpret_cast<uint8_t*>(rec_addr) + E.type_inner, &inner_rec, sizeof(inner_rec));
    }
};

void run_tests() {
    FakeRefl refl;

    // 1. Basic graph: scalar, enum, bitmask, typedef chain, blob array, base/derived struct, self-referential struct.
    const uintptr_t r_u32 = refl.make_type("uint32", K_U32, 4);
    const uintptr_t r_f32 = refl.make_type("float", K_F32, 4);
    const uintptr_t r_enum = refl.make_type("keen::Color", K_ENUM, 4, r_u32, {}, {{"Red", 1}, {"Blue", 2}});
    const uintptr_t r_bm = refl.make_type("keen::ColorFlags", K_BM8, 1, r_enum);
    const uintptr_t r_td1 = refl.make_type("keen::ScalarAlias", K_TYPEDEF, 4, r_u32);
    const uintptr_t r_td2 = refl.make_type("keen::ScalarAlias2", K_TYPEDEF, 4, r_td1);
    const uintptr_t r_base = refl.make_type("keen::BaseObj", K_STRUCT, 8, 0, {{"id", r_u32, 0}, {"color", r_enum, 4}});
    const uintptr_t r_derived =
        refl.make_type("keen::DerivedObj", K_STRUCT, 20, r_base, {{"weight", r_f32, 8}, {"flags", r_bm, 12}, {"alias", r_td2, 16}});
    const uintptr_t r_arr = refl.make_type("keen::BlobArray<keen::DerivedObj>", K_BLOBARRAY, 8, r_derived);

    // Zero-hash edge case (a valid type whose hash happens to be 0).
    const uintptr_t r_zero = refl.make_type("keen::ZeroHashType", K_U32, 4, 0, {}, {}, true, 0u, true);

    // Cyclic bitmask safety (malformed inner_rec pointing to itself must not hang or publish half-built).
    const uintptr_t r_cycbm = refl.make_type("keen::CyclicMask", K_BM8, 1, 0);
    refl.patch_inner(r_cycbm, r_cycbm);

    const TType* t_u32 = type_named("uint32");
    const TType* t_derived = type_named("keen::DerivedObj");
    const TType* t_arr = type_named("keen::BlobArray<keen::DerivedObj>");
    const TType* t_td2 = type_named("keen::ScalarAlias2");
    const TType* t_bm = type_named("keen::ColorFlags");
    const TType* t_zero = type_hash(0u);
    const TType* t_cycbm = type_at(r_cycbm);

    check(t_u32 && t_u32->kind == K_U32, "uint32 loaded");
    check(t_derived && t_derived->fields.size() == 5, "derived has base+own fields");
    check(t_derived->fields[0].name == "id" && t_derived->fields[2].name == "weight", "base fields come first");
    check(t_derived->field("id")->type() == t_u32, "TField::type resolves base field");
    check(t_derived->field("weight")->type() && t_derived->field("weight")->type()->kind == K_F32, "TField::type resolves own field");
    check(t_arr && t_arr->rec == r_arr && t_arr->inner() == t_derived, "TType::inner resolves element");
    check(t_td2 && t_td2->resolved() == t_u32, "TType::resolved follows typedef chain");
    check(t_bm && t_bm->en && t_bm->en->values.size() == 2 && t_bm->en->values[1].first == "Blue", "bitmask inherits enum values");
    check(t_zero && t_zero->rec == r_zero && t_zero->hash == 0u && t_zero->name == "keen::ZeroHashType", "hash==0 type resolves");
    check(t_cycbm && t_cycbm->kind == K_BM8 && !t_cycbm->en, "cyclic bitmask terminates cleanly");

    // Aggregate-init and copyability compatibility for TField (used in tests and vector growth).
    TField agg{"sample", r_u32, 12};
    TField copy = agg;
    check(agg.type() == t_u32 && copy.type() == t_u32, "TField aggregate init & copy");

    // 2. Lock-free proof: while Thread A is blocked inside load(slow_rec) holding g_mu, Thread B must complete
    // TField::type(), TType::inner(), TType::resolved(), type_hash(), type_named(), and type_at() on loaded types
    // without blocking on g_mu.
    const uintptr_t r_slow = refl.make_type("keen::SlowLoadedType", K_U32, 4);
    {
        std::lock_guard lk(g_gate_mu);
        g_gate_entered = false;
        g_gate_release = false;
    }
    g_gate_rec.store(r_slow, std::memory_order_release);

    const TType* slow_loaded = nullptr;
    std::thread loader([&] { slow_loaded = type_at(r_slow); });

    {
        std::unique_lock lk(g_gate_mu);
        const bool entered = g_gate_cv.wait_for(lk, std::chrono::seconds(2), [] { return g_gate_entered; });
        check(entered, "loader entered rd() inside load(slow_rec)");
    }

    // Now g_mu is definitely held by `loader`. Run lookups on another thread with a short timeout.
    std::mutex probe_mu;
    std::condition_variable probe_cv;
    bool probe_done = false;
    bool probe_match = false;
    std::thread probe([&] {
        const TType* p1 = t_derived->field("id")->type();
        const TType* p2 = t_arr->inner();
        const TType* p3 = t_td2->resolved();
        const TType* p4 = type_hash(t_derived->hash);
        const TType* p5 = type_named("keen::DerivedObj");
        const TType* p6 = type_at(r_derived);
        const TType* p7 = type_hash(0u);
        const bool ok = (p1 == t_u32 && p2 == t_derived && p3 == t_u32 && p4 == t_derived && p5 == t_derived &&
                         p6 == t_derived && p7 == t_zero);
        std::lock_guard lk(probe_mu);
        probe_match = ok;
        probe_done = true;
        probe_cv.notify_all();
    });

    bool finished_while_locked = false;
    {
        std::unique_lock lk(probe_mu);
        finished_while_locked = probe_cv.wait_for(lk, std::chrono::milliseconds(400), [&] { return probe_done; });
    }

    // Release loader so both threads always join cleanly even on failure.
    {
        std::lock_guard lk(g_gate_mu);
        g_gate_release = true;
        g_gate_cv.notify_all();
    }
    g_gate_rec.store(0, std::memory_order_release);
    loader.join();
    probe.join();

    check(finished_while_locked, "lock-free lookups blocked on g_mu while another type was loading");
    check(probe_match, "lock-free lookups returned expected pointers");
    check(slow_loaded && slow_loaded->name == "keen::SlowLoadedType", "slow type finished loading");
    check(type_hash(slow_loaded->hash) == slow_loaded, "slow type visible in hash table afterwards");

    // 3. Late-loaded types: initial misses must not poison caches; later visibility resolves and caches.
    const std::string late_name = "keen::LateHashType";
    const uint32_t late_h = fnv1a(late_name);
    check(type_hash(late_h) == nullptr, "unknown hash returns nullptr before registration");
    const uintptr_t r_late_hash = refl.make_type(late_name, K_U32, 4, 0, {}, {}, false, 0, false);
    check(type_hash(late_h) == nullptr, "still nullptr before type_by_hash registers it");
    register_type_hash(late_h, r_late_hash);
    const TType* t_late_hash = type_hash(late_h);
    check(t_late_hash && t_late_hash->name == late_name, "late-registered hash resolves on next call");

    const uintptr_t r_late_target = refl.make_type("keen::LateTarget", K_F32, 4);
    const uintptr_t r_late_holder = refl.make_type("keen::LateHolder", K_STRUCT, 4, 0, {{"v", r_late_target, 0}});
    const uintptr_t r_late_td = refl.make_type("keen::LateTypedef", K_TYPEDEF, 4, r_late_target);
    const uintptr_t r_late_arr = refl.make_type("keen::BlobArray<keen::LateTarget>", K_BLOBARRAY, 8, r_late_target);

    const TType* t_late_holder = type_at(r_late_holder);
    const TType* t_late_td = type_at(r_late_td);
    const TType* t_late_arr = type_at(r_late_arr);
    check(t_late_holder && t_late_td && t_late_arr, "holder/td/arr loaded before target readable");

    g_fail_rec.store(r_late_target, std::memory_order_release);
    check(t_late_holder->field("v")->type() == nullptr, "TField::type nullptr while target unreadable");
    check(t_late_arr->inner() == nullptr, "TType::inner nullptr while target unreadable");
    check(t_late_td->resolved() == nullptr, "TType::resolved nullptr while target unreadable");
    g_fail_rec.store(0, std::memory_order_release);

    const TType* t_late_target = t_late_holder->field("v")->type();
    check(t_late_target && t_late_target->name == "keen::LateTarget", "TField::type succeeds once readable");
    check(t_late_arr->inner() == t_late_target, "TType::inner succeeds once readable");
    check(t_late_td->resolved() == t_late_target, "TType::resolved succeeds once readable");

    // 3b. Struct whose own_fields table is transiently unreadable must not poison g_by_rec/g_by_hash:
    // once readable, the next call must load all fields cleanly and publish lock-free.
    const uintptr_t r_trans_struct =
        refl.make_type("keen::TransientFieldStruct", K_STRUCT, 8, 0, {{"a", r_u32, 0}, {"b", r_f32, 4}});
    uintptr_t trans_fields_ptr = 0;
    std::memcpy(&trans_fields_ptr, reinterpret_cast<const uint8_t*>(r_trans_struct) + E.type_fields, sizeof(trans_fields_ptr));
    g_fail_rec.store(trans_fields_ptr, std::memory_order_release);
    check(type_at(r_trans_struct) == nullptr, "struct with unreadable own_fields returns nullptr");
    check(type_named("keen::TransientFieldStruct") == nullptr, "struct with unreadable own_fields not poisoned in hash map");
    g_fail_rec.store(0, std::memory_order_release);
    const TType* t_trans = type_named("keen::TransientFieldStruct");
    check(t_trans && t_trans->fields.size() == 2 && t_trans->field("b")->type() == type_at(r_f32),
          "struct recovers cleanly once own_fields becomes readable");

    // 4. Concurrent multi-thread TSan stress: two-thread same-type barrier race + table growth past initial slots
    //    + concurrent first-load discovery + late registration + hot reads.
    constexpr size_t kStressTypes = 600;
    std::vector<uintptr_t> stress_recs;
    std::vector<uint32_t> stress_hashes;
    std::vector<uintptr_t> stress_arrs;
    std::vector<uintptr_t> stress_tds;
    stress_recs.reserve(kStressTypes);
    stress_hashes.reserve(kStressTypes);
    stress_arrs.reserve(kStressTypes);
    stress_tds.reserve(kStressTypes);

    for (size_t i = 0; i < kStressTypes; ++i) {
        const std::string qn = "keen::Stress_" + std::to_string(i);
        const bool delayed = (i % 5 == 0);
        const uintptr_t rec = refl.make_type(qn, K_STRUCT, 16, r_base,
                                             {{"val", r_u32, 8}, {"next", i ? stress_recs[i - 1] : r_f32, 12}}, {}, false, 0,
                                             !delayed);
        stress_recs.push_back(rec);
        stress_hashes.push_back(fnv1a(qn));
        stress_arrs.push_back(refl.make_type("keen::BlobArray<" + qn + ">", K_BLOBARRAY, 8, rec));
        stress_tds.push_back(refl.make_type("keen::Alias_" + std::to_string(i), K_TYPEDEF, 16, rec));
    }

    // Explicit same-type race: 8 threads hit the exact same never-loaded types simultaneously on a barrier.
    {
        constexpr size_t kRaceTypes = 64;
        std::vector<uintptr_t> race_recs;
        std::vector<uint32_t> race_hashes;
        race_recs.reserve(kRaceTypes);
        race_hashes.reserve(kRaceTypes);
        for (size_t i = 0; i < kRaceTypes; ++i) {
            const std::string qn = "keen::SameTypeRace_" + std::to_string(i);
            race_recs.push_back(refl.make_type(qn, K_STRUCT, 8, 0, {{"x", r_u32, 0}, {"y", r_f32, 4}}));
            race_hashes.push_back(fnv1a(qn));
        }
        std::atomic<int> arrived{0};
        std::atomic<bool> go{false};
        std::atomic<bool> mismatch{false};
        std::vector<std::vector<const TType*>> seen(8, std::vector<const TType*>(kRaceTypes, nullptr));
        std::vector<std::thread> racers;
        for (int tid = 0; tid < 8; ++tid) {
            racers.emplace_back([&, tid] {
                arrived.fetch_add(1, std::memory_order_acq_rel);
                while (!go.load(std::memory_order_acquire)) std::this_thread::yield();
                for (size_t i = 0; i < kRaceTypes; ++i) {
                    const TType* t = (tid & 1) ? type_hash(race_hashes[i]) : type_at(race_recs[i]);
                    if (!t || t->fields.size() != 2 || t->fields[0].type() != t_u32)
                        mismatch.store(true, std::memory_order_relaxed);
                    seen[static_cast<size_t>(tid)][i] = t;
                }
            });
        }
        while (arrived.load(std::memory_order_acquire) < 8) std::this_thread::yield();
        go.store(true, std::memory_order_release);
        for (auto& th : racers) th.join();
        check(!mismatch.load(std::memory_order_acquire), "8-thread same-type race loaded every field cleanly");
        for (size_t i = 0; i < kRaceTypes; ++i)
            for (int tid = 1; tid < 8; ++tid)
                check(seen[static_cast<size_t>(tid)][i] == seen[0][i], "all threads saw identical TType* for same type");
    }

    std::atomic<bool> start_go{false};
    std::atomic<bool> late_published{false};
    std::atomic<bool> any_err{false};

    // Publisher thread registers delayed hashes mid-flight.
    std::thread publisher([&] {
        while (!start_go.load(std::memory_order_acquire)) std::this_thread::yield();
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
        for (size_t i = 0; i < kStressTypes; i += 5) register_type_hash(stress_hashes[i], stress_recs[i]);
        late_published.store(true, std::memory_order_release);
    });

    constexpr int kThreads = 8;
    std::vector<std::thread> workers;
    workers.reserve(kThreads);
    for (int tid = 0; tid < kThreads; ++tid) {
        workers.emplace_back([&, tid] {
            while (!start_go.load(std::memory_order_acquire)) std::this_thread::yield();
            for (int round = 0; round < 12; ++round) {
                for (size_t k = 0; k < kStressTypes; ++k) {
                    const size_t i = (k + static_cast<size_t>(tid * 17 + round * 13)) % kStressTypes;
                    const TType* t = type_hash(stress_hashes[i]);
                    if (t) {
                        if (t->hash != stress_hashes[i] || t->fields.size() != 4) any_err.store(true, std::memory_order_relaxed);
                        const TType* f0 = t->fields[0].type();
                        const TType* f2 = t->fields[2].type();
                        const TType* f3 = t->fields[3].type();
                        if (!f0 || !f2 || !f3) any_err.store(true, std::memory_order_relaxed);
                    }
                    const TType* ta = type_at(stress_arrs[i]);
                    if (!ta || !ta->inner() || ta->inner()->rec != stress_recs[i]) any_err.store(true, std::memory_order_relaxed);
                    const TType* td = type_at(stress_tds[i]);
                    if (!td || !td->resolved() || td->resolved()->rec != stress_recs[i]) any_err.store(true, std::memory_order_relaxed);
                    // Unknown hash miss path under contention.
                    if (type_hash(0xdead0000u + static_cast<uint32_t>(tid)) != nullptr) any_err.store(true, std::memory_order_relaxed);
                }
            }
            // Wait for late hashes to be published and verify every delayed type resolves.
            while (!late_published.load(std::memory_order_acquire)) std::this_thread::yield();
            for (size_t i = 0; i < kStressTypes; i += 5) {
                const TType* t = type_hash(stress_hashes[i]);
                if (!t || t->rec != stress_recs[i] || t->fields.size() != 4) any_err.store(true, std::memory_order_relaxed);
            }
        });
    }

    start_go.store(true, std::memory_order_release);
    publisher.join();
    for (auto& w : workers) w.join();

    check(!any_err.load(std::memory_order_acquire), "concurrent TSan stress completed with zero errors");

    // 5. After heavy growth (1,800+ types in the tables), lock-free lookups MUST STILL bypass g_mu!
    const uintptr_t r_slow2 = refl.make_type("keen::SlowAfterGrowth", K_U32, 4);
    {
        std::lock_guard lk(g_gate_mu);
        g_gate_entered = false;
        g_gate_release = false;
    }
    g_gate_rec.store(r_slow2, std::memory_order_release);
    std::thread loader2([&] { (void)type_at(r_slow2); });
    {
        std::unique_lock lk(g_gate_mu);
        check(g_gate_cv.wait_for(lk, std::chrono::seconds(2), [] { return g_gate_entered; }), "loader2 holds g_mu");
    }
    std::atomic<bool> grown_ok{false};
    std::mutex gmu;
    std::condition_variable gcv;
    bool gdone = false;
    std::thread probe2([&] {
        bool ok = true;
        for (size_t i = 0; i < kStressTypes; i += 19) {
            if (type_at(stress_recs[i]) != type_hash(stress_hashes[i])) ok = false;
        }
        grown_ok.store(ok, std::memory_order_release);
        std::lock_guard lk(gmu);
        gdone = true;
        gcv.notify_all();
    });
    bool finished_grown = false;
    {
        std::unique_lock lk(gmu);
        finished_grown = gcv.wait_for(lk, std::chrono::milliseconds(400), [&] { return gdone; });
    }
    {
        std::lock_guard lk(g_gate_mu);
        g_gate_release = true;
        g_gate_cv.notify_all();
    }
    g_gate_rec.store(0, std::memory_order_release);
    loader2.join();
    probe2.join();
    check(finished_grown && grown_ok.load(std::memory_order_acquire),
          "lock-free lookups stay lock-free after multiple table growths");

    std::printf("gamedata-types-test: %d checks passed\n", g_checks);
}

}  // namespace

int main() {
    try {
        run_tests();
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr, "gamedata-types-test FAIL: %s\n", e.what());
        return 1;
    }
}
