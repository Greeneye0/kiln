// SPDX-License-Identifier: MIT
// Reuse the existing host seams and assertions; each invocation has a fresh process-wide store.
// KILN_ASSETS_VFX_BASELINE compiles only the exact boundary test against baseline store.cpp.
#define main previous_store_main
#include "test_store.cpp"
#undef main
#include <filesystem>
#include <fstream>
#include <future>
#ifndef KILN_ASSETS_VFX_BASELINE
#include "vfx_preflight.h"

// Production hook body; just the original call and guarded memory copy are host seams.
namespace vfx_hook {
using namespace ka;
bool readable = true, error = false;
bool rd(uintptr_t address, void* out, size_t bytes) {
    if (!readable) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), bytes);
    return true;
}
TypeList* orig_by_type(TypeList* out, uintptr_t S, uint32_t type, uint32_t*) {
    *out = {};
    game_type_list(S, type, &out->keys, &out->count);
    out->error = error ? 0x12 : 0;
    return out;
}
#include "vfx_copy_keys.inc"
#include "vfx_by_type.inc"
TypeList* hk_by_type(TypeList* out, uintptr_t S, uint32_t type, uint32_t* p) {
    orig_by_type(out, S, type, p);
    merge_by_type_out(out, type);
    return out;
}
}  // namespace vfx_hook
#endif

namespace {
constexpr uint32_t vtype = 0xe64ee036u;
Key vk(uint32_t id, uint32_t part = 0) {
    Key k{};
    std::memcpy(k.g, &id, 4);
    k.g[15] = 0x77;
    k.type = vtype;
    k.part = part;
    return k;
}
#ifndef KILN_ASSETS_VFX_BASELINE
void word(std::vector<uint8_t>& b, size_t at, uint32_t n) { std::memcpy(b.data() + at, &n, 4); }
void write(const std::filesystem::path& path, const std::vector<uint8_t>& b) {
    std::ofstream f(path, std::ios::binary | std::ios::trunc);
    f.write(reinterpret_cast<const char*>(b.data()), b.size());
    if (!f) std::abort();
}
// Synthetic metadata: two type bundles, nonidentity order, and a repeated VFX alias. No resource bytes.
std::vector<uint8_t> archive() {
    constexpr uint32_t n = 1575, types = 0x90, bundles = types + 8, order = bundles + 24, keys = order + (n + 2) * 4;
    std::vector<uint8_t> b(keys + (n + 1) * 32, 0);
    std::memcpy(b.data(), "KFC4", 4);
    word(b, 4, b.size());
    word(b, 8, 12);
    const auto loc = [&](size_t at, uint32_t off, uint32_t count) { word(b, at, off - at); word(b, at + 4, count); };
    loc(0x38, order, n + 2); loc(0x60, keys, n + 1); loc(0x78, types, 2); loc(0x80, bundles, 2);
    word(b, types, 0x12345678); word(b, types + 4, vtype);
    word(b, bundles + 8, 1); word(b, bundles + 12 + 4, 1); word(b, bundles + 12 + 8, n + 1);
    Key other = vk(0); other.type = 0x12345678;
    std::memcpy(b.data() + keys, &other, sizeof other);
    for (uint32_t i = 1; i <= n; ++i) {
        const Key k = vk(i);
        std::memcpy(b.data() + keys + i * 32, &k, sizeof k);
        word(b, order + i * 4, n + 1 - i);
    }
    word(b, order + (n + 1) * 4, 1);  // duplicate alias
    return b;
}
#endif
void stock() {
    for (uint32_t i = 1; i <= 1575; ++i) g_game[vk(i)] = {i, "STOCK"};
}
#ifndef KILN_ASSETS_VFX_BASELINE
void start(const std::filesystem::path& p, uint32_t capacity = 2048) {
    write(p, archive());
    vfx_preflight_start(p.wstring(), capacity);
}
KilnAssetsVfxBudget budget() {
    KilnAssetsVfxBudget b{sizeof b, 0, 0, 0};
    check(op_vfx_budget(&b) == KILN_OK, "VFX census is available");
    return b;
}
#endif
std::vector<KilnAssetKey> listed() {
    std::vector<KilnAssetKey> v(70000);
    size_t n = 0;
    check(op_resource_list(vtype, v.data(), v.size(), &n) == KILN_OK, "actual VFX list is readable");
    v.resize(n);
    return v;
}
void boundary(uint32_t raw_flags) {
    check(put(100, vk(10000), "RAW", raw_flags) == KILN_OK, "one external raw VFX accepted before ResourceInit");
    size_t accepted = 0, refused = 0;
    for (uint32_t i = 0; i < 473; ++i) {
        const auto r = put(200, vk(20000 + i), "COOKED", KILN_ASSET_PUT_NEW);
        accepted += r == KILN_OK;
        refused += r == KILN_ERR_UNAVAILABLE;
    }
    check(accepted == 472 && refused == 1, "1575 stock + 1 raw leaves 472 of 473 hypothetical cooked adds (2049th refused)");
#ifndef KILN_ASSETS_VFX_BASELINE
    check(budget().reserved == 473, "pre-bind budget shares all raw/cooker reservations");
    check(logged(0, "owner 200 resource", "VFX capacity exhausted"), "full refusal names owner/key and reason");
#endif
    g_S = 1; on_resource_system_ready(1);
    check(listed().size() == 2048, "final merged list stays exactly at the stock 2048 cap");
    const auto rejected = ak(vk(20472));
    const void* ptr = nullptr; size_t n = 0;
    check(op_resource_data(&rejected, &ptr, &n) == KILN_ERR_NOT_FOUND, "refused resource is not readable or served");
    check(put(201, vk(30000), "LATE", 0) == KILN_ERR_UNAVAILABLE, "late ANY callers share the exhausted budget");
}
#ifndef KILN_ASSETS_VFX_BASELINE
void retries() {
    check(put(100, vk(10000), "A", 0) == KILN_OK && put(101, vk(10000), "B", 0) == KILN_OK,
          "overlapping owners reserve one distinct ANY key");
    check(put(100, vk(10000), "A2", KILN_ASSET_PUT_NEW) == KILN_OK && budget().reserved == 1,
          "replacement by same owner does not double reserve");
    op_revert_owner(100);
    check(budget().reserved == 1, "another owner keeps the shared reservation");
    op_revert_owner(101);
    check(budget().reserved == 0, "pre-bind prepare rollback releases the reservation");
    check(put(102, vk(10001), "RETRY", 0) == KILN_OK, "prepare retry can use released room");
    store_owner_retired(102); store_drain_retired();
    check(budget().reserved == 0, "retired unbound owner releases room");
    while (!store_cleanup_idle()) std::this_thread::yield();
    check(put(102, vk(10001), "REVOKED", 0) == KILN_ERR_REVOKED, "retired owner cannot reserve again");
    check(put(103, vk(10002), "BOUND", 0) == KILN_OK, "another prepare reserves the freed room");
    g_S = 1; on_resource_system_ready(1);
    op_revert_owner(103);
    check(budget().reserved == 1 && listed().size() == 1575, "bound removal retains lifetime room while removing the live listing");
    check(put(104, vk(10003), "NO ROOM", 0) == KILN_ERR_UNAVAILABLE, "a removed bound key cannot lend its slot to a different GUID");
    check(put(104, vk(10002), "AGAIN", 0) == KILN_OK && put(105, vk(10002), "WINNER", 0) == KILN_OK,
          "the same lifetime key can be restored by overlapping owners");
    check(listed().size() == 1576 && op_resource_new_count(vtype) == 1, "duplicate owners enumerate and count their key once");
    check(read(vk(10002)) == "WINNER", "overlap preserves normal last-owner precedence");
    op_revert_owner(105);
    check(read(vk(10002)) == "AGAIN", "retiring winner restores the earlier owner's bytes");
}
void originals() {
    check(put(100, vk(1), "OVERRIDE", 0) == KILN_OK && put(101, vk(2), "EXPLICIT", KILN_ASSET_PUT_OVERRIDE) == KILN_OK,
          "stock replacements accepted at full capacity in ANY and override modes");
    check(put(102, vk(3), "SKIP", KILN_ASSET_PUT_NEW) == KILN_OK, "NEW stock key keeps existing skip semantics");
    check(put(103, vk(90000), "ABSENT", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && budget().reserved == 0,
          "missing override cannot reserve or synthesize a new key");
    g_S = 1; on_resource_system_ready(1);
    check(listed().size() == 1575 && read(vk(1)) == "OVERRIDE" && read(vk(3)) == "STOCK",
          "stock replacements add no enumeration aliases; skipped NEW leaks no bytes");
    const auto absent = ak(vk(90000)); const void* p; size_t n;
    check(op_resource_data(&absent, &p, &n) == KILN_ERR_NOT_FOUND, "missing override leaks no bytes through resource_data");
    g_fake_lookup_missing = true;
    check(put(104, vk(4), "BAD LOOKUP", 0) == KILN_ERR_UNAVAILABLE && by_handle(4) == "<not served>",
          "failed stock lookup never synthesizes or serves an original key");
    const auto failed = ak(vk(4));
    check(op_resource_data(&failed, &p, &n) == KILN_ERR_NOT_FOUND, "failed stock bind does not leak the rejected override bytes");
    g_fake_lookup_missing = false;
    Key other = vk(91000); other.type = 0x12345678;
    check(put(100, other, "ORDINARY", 0) == KILN_OK && read(other) == "ORDINARY", "non-VFX resource behavior is unchanged");
}
void actual_enumeration() {
    check(put(100, vk(10000), "OUR", 0) == KILN_OK, "one new VFX admitted from disk census");
    g_S = 1; on_resource_system_ready(1);
    check(listed().size() == 1576, "initial actual merge includes our addition");
    g_game[vk(11000)] = {11000, "THIRD PARTY"};
    check(budget().reserved == 2, "budget includes foreign native additions beyond the disk census");
    check(listed().size() == 1576 && read(vk(11000)) == "THIRD PARTY",
          "extra native original consumes room: final guard omits our additions and preserves other-loader keys");
    check(put(101, vk(12000), "LATE", 0) == KILN_ERR_UNAVAILABLE, "late put uses actual native keys beyond the disk census");
    std::vector<Key> merged;
    check(vfx_merge({vk(1), vk(1), vk(2)}, {vk(2), vk(3), vk(3)}, 3, &merged) && merged.size() == 3,
          "original aliases and overlapping additions count and enumerate once");
    check(!vfx_merge({vk(1), vk(2), vk(3)}, {vk(4)}, 2, &merged) && merged.size() == 3,
          "an already-overfull foreign list is preserved whole without our additions");
    g_fake_vfx_readable = false;
    check(put(101, vk(12001), "UNREADABLE", 0) == KILN_ERR_UNAVAILABLE, "unreadable actual enumeration fails closed on new VFX");
}
void bind_fallout(bool readable) {
    check(put(100, vk(10000), "PENDING", 0) == KILN_OK, "boot raw addition reserves its slot");
    check(put(101, vk(1), "STOCK OVERRIDE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "stock override is prepared alongside it");
    if (readable) g_game[vk(11000)] = {11000, "THIRD PARTY"};
    g_fake_vfx_readable = readable;
    g_S = 1; on_resource_system_ready(1);
    const auto k = ak(vk(10000)); const void* p; size_t n;
    check(op_resource_data(&k, &p, &n) == KILN_ERR_NOT_FOUND, "failed bind is neither synthesized nor readable");
    check(read(vk(1)) == "STOCK OVERRIDE", "failed new bind preserves stock replacements");
    check(logged(0, "owner 100 resource", "refused"), "bind fallout logs the refused owner/key");
    g_fake_vfx_readable = true;
    check(listed().size() == (readable ? 1576 : 1575), "bind fallout preserves the complete original listing without the refused key");
}

KilnResult named_put(KilnOwner owner, const Key& key, const std::string& mod, uint32_t flags = 0) {
    const KilnAssetKey k = ak(key);
    return op_vfx_resource_put(owner, {mod.data(), mod.size()}, &k, "COOKED", 6, flags);
}
std::vector<Key> hook_list() {
    TypeList out{};
    check(vfx_hook::hk_by_type(&out, 1, vtype, nullptr) == &out && !out.error, "production VFX type-list hook returns a readable list");
    std::vector<Key> keys(out.count);
    for (size_t i = 0; i < keys.size(); ++i) std::memcpy(&keys[i], out.keys + i * 32, sizeof(Key));
    return keys;
}
std::vector<ResourceRegistration> registrations() {
    std::vector<ResourceRegistration> out;
    ReadGuard reading;
    if (const ResView* view = g_res.load()) {
        std::vector<Key> added;
        view->new_keys(vtype, &added);
        vfx_omitted(*view, added, {}, &out);
    }
    return out;
}
void reentrant_reporter() {
    kiln::boot::g_fault_reported = [] {
        {
            std::unique_lock pending(g_pending_mu, std::try_to_lock);
            check(pending.owns_lock(), "activation callback runs outside the pending mutex");
        }
        {
            ReadGuard reading;
            const ResView* view = g_res.load();
            std::unique_lock merged(view->merged_mu, std::try_to_lock);
            check(merged.owns_lock(), "activation callback runs outside the merged mutex");
        }
        Key other = vk(99000); other.type = 0x12345678;
        // Republishing waits for readers, so this also detects a callback inside the hook's ReadGuard.
        check(put(900, other, "REPORTER", 0) == KILN_OK && read(other) == "REPORTER",
              "activation callback can republish the store after all reader guards have left");
    };
}
bool fault(const std::string& mod, const Key& k, const std::string& why) {
    for (const auto& f : kiln::boot::g_faults)
        if (f.mod == mod && f.kind == "assets" && f.key == key_str(k) && f.why.find(why) != std::string::npos) return true;
    return false;
}
void provenance_bind() {
    std::string mod = "cooker.required";
    check(named_put(200, vk(10000), mod) == KILN_OK, "cooker puts a named resource before binding");
    mod.assign(mod.size(), 'x');
    g_boot_required_owner[201] = "raw.required";
    check(put(201, vk(10000), "RAW", 0) == KILN_OK && put(202, vk(10000), "NATIVE", 0) == KILN_OK,
          "required raw and unknown native sources share the same pending key");
    g_game[vk(11000)] = {11000, "FOREIGN"};
    reentrant_reporter();
    g_S = 1; on_resource_system_ready(1);
    check(kiln::boot::g_faults.size() == 2 && fault("cooker.required", vk(10000), "capacity") &&
              fault("raw.required", vk(10000), "capacity"),
          "late bind refusal retains copied cooker mod and resolves required raw owner in production reporter");
    check(logged(0, "cooker.required owner 200 resource " + key_str(vk(10000)), "capacity") &&
              logged(0, "raw.required owner 201 resource " + key_str(vk(10000)), "capacity") &&
              logged(0, "<unknown> owner 202 resource " + key_str(vk(10000)), "capacity"),
          "all affected sources log mod identity or unknown, owner, key and refusal reason");
    on_resource_system_ready(1);
    check(kiln::boot::g_faults.size() == 2, "repeat binding does not duplicate activation faults");
    check(hook_list().size() == 1576 && read(vk(11000)) == "FOREIGN" && read(vk(10000)) == "<result 2>",
          "late bind refusal preserves originals and foreign keys without serving refused bytes");
}
void provenance_final() {
    check(named_put(200, vk(10000), "cooker.required") == KILN_OK, "named cooker addition prepared");
    g_boot_required_owner[201] = "raw.required";
    vfx_required_owner(201, "raw.required");  // as load_profile_manifests notes it
    check(put(201, vk(10001), "RAW", 0) == KILN_OK && put(202, vk(10002), "NATIVE", 0) == KILN_OK &&
              named_put(203, vk(10003), "preserved.mod") == KILN_OK, "raw, native and overlapping-original candidates prepared");
    g_S = 1; on_resource_system_ready(1);
    check(hook_list().size() == 1579 && kiln::boot::g_faults.empty(), "initial actual hook merge fits without any faults");
    g_game[vk(10003)] = {10003, "FOREIGN ALIAS"};
    for (uint32_t i = 11000; i < 11003; ++i) g_game[vk(i)] = {i, "FOREIGN"};  // no room left for any addition
    reentrant_reporter();
    const auto keys = hook_list();
    VfxKeys present(keys.begin(), keys.end());
    bool originals_present = true;
    for (const auto& [k, unused] : g_game) originals_present &= present.count(k) != 0;
    check(keys.size() == 1579 && originals_present && !present.count(vk(10000)) && !present.count(vk(10001)) && !present.count(vk(10002)),
          "overflow leaves every original and foreign key, with no Kiln-only additions");
    check(kiln::boot::g_faults.size() == 2 && fault("cooker.required", vk(10000), "effect table has room for 0") &&
              fault("raw.required", vk(10001), "effect table has room for 0"),
          "final hook omission reports named cooker and required raw sources only for absent keys");
    check(logged(0, "assets: cooker.required: 1 effect(s) not loaded", "and 0 are left") &&
              logged(0, "assets: raw.required: 1 effect(s) not loaded", "The rest of the mod works.") &&
              logged(0, "assets: owner 202: 1 effect(s) not loaded", "table has room for 0"),
          "each left-out mod, or unknown owner, is named in one line");
    check(!logged(0, "resource " + key_str(vk(10000)), "refused"), "a full table writes no line per effect");
    hook_list(); hook_list(); listed();
    check(kiln::boot::g_faults.size() == 2, "repeat hooks and public list share per-registration omission deduplication");
}
void provenance_unreadable() {
    check(named_put(200, vk(10000), "cooker.required") == KILN_OK, "named addition prepared for unreadable enumeration");
    g_S = 1; on_resource_system_ready(1);
    reentrant_reporter();
    vfx_hook::readable = false;
    check(hook_list().size() == 1575 && fault("cooker.required", vk(10000), "unreadable"),
          "unreadable original hook list preserves original output and reports absent addition");
    vfx_hook::readable = true; vfx_hook::error = true;
    TypeList out{};
    vfx_hook::hk_by_type(&out, 1, vtype, nullptr);
    check(out.error == 0x12 && out.count == 1575, "original enumeration error is preserved");
    g_fake_vfx_readable = false;
    size_t count = 0;
    check(op_resource_list(vtype, nullptr, 0, &count) == KILN_ERR_UNAVAILABLE && kiln::boot::g_faults.size() == 1,
          "unreadable hook/public-list failures report the same omission only once");
    g_fake_vfx_readable = true; vfx_hook::error = false;
    check(hook_list().size() == 1576, "recovered enumeration can serve the addition again");
}
void provenance_retry() {
    // S can precede assets' on_ready and every prepare. Empty early binds must retain no fault provenance.
    check(store_note_resource_system(1), "resource system appears before prepare");
    on_resource_system_ready(1); on_resource_system_ready(1);
    check(named_put(200, vk(10000), "old.prepare") == KILN_OK, "early-S prepare binds immediately");
    const auto old = registrations();
    check(named_put(200, vk(10000), "replacement.prepare") == KILN_OK, "same owner's re-registration takes new provenance");
    report_vfx_omissions(old, "synthetic final omission");
    check(kiln::boot::g_faults.empty(), "stale enumeration cannot attribute an old omission to the replacement mod");
    const auto replaced = registrations();
    op_revert_owner(200);
    check(named_put(201, vk(10000), "retry.prepare") == KILN_OK, "prepare rollback permits a new owner of the same key");
    report_vfx_omissions(replaced, "synthetic final omission");
    check(kiln::boot::g_faults.empty(), "rolled-back owner's omission cannot fault the retry owner");
    reentrant_reporter();
    report_vfx_omissions(registrations(), "synthetic final omission");
    report_vfx_omissions(registrations(), "synthetic final omission");
    check(kiln::boot::g_faults.size() == 1 && fault("retry.prepare", vk(10000), "synthetic"), "current registration reports once");
    check(named_put(201, vk(10000), "retry.again") == KILN_OK, "a fresh put resets omission deduplication and provenance");
    report_vfx_omissions(registrations(), "synthetic final omission");
    check(kiln::boot::g_faults.size() == 2 && fault("retry.again", vk(10000), "synthetic"), "fresh registration can report the same reason again");
    check(put(201, vk(10000), "NATIVE", 0) == KILN_OK, "legacy put replaces the resource without cooker identity");
    report_vfx_omissions(registrations(), "synthetic final omission");
    check(kiln::boot::g_faults.size() == 2 && logged(0, "<unknown> owner 201 resource", "synthetic"),
          "legacy replacement clears stale cooker mod provenance and remains a native diagnostic");
    const KilnAssetKey k = ak(vk(10000));
    check(op_vfx_resource_put(201, {nullptr, 1}, &k, "X", 1, 0) == KILN_ERR_INVALID_ARGUMENT,
          "named put rejects a missing nonempty mod span");
}
// An owner's override of its own VFX (a mod's second Gate write of it): new bytes under the same handle, the same room.
void own_override() {
    const Key k = vk(10000), early = vk(10001);
    const auto handle = [](const Key& key) {
        ReadGuard g;
        const Served* sv = g_res.load()->key(key);
        return sv && sv->is_new ? sv->handle : 0u;
    };
    check(put(100, early, "EARLY", KILN_ASSET_PUT_NEW) == KILN_OK && put(100, early, "EARLY-2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && budget().reserved == 1,
          "before binding, an override of its own VFX keeps its room");
    g_S = 1; on_resource_system_ready(1);
    check(read(early) == "EARLY-2" && handle(early) && by_handle(handle(early)) == "EARLY-2" && listed().size() == 1576, "and is the VFX the game gets");
    check(put(100, k, "ONE", 0) == KILN_OK, "a new VFX");
    const uint32_t h = handle(k);
    check(h && put(100, k, "TWO-LONGER", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && handle(k) == h && by_handle(h) == "TWO-LONGER" && read(k) == "TWO-LONGER",
          "an override by its owner: new bytes, the same handle (" + read(k) + ")");
    check(listed().size() == 1577 && budget().reserved == 2, "listed once, no more room taken");
    check(named_put(101, k, "other.mod", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && handle(k) == h && by_handle(h) == "COOKED" && listed().size() == 1577 && budget().reserved == 2,
          "another owner's override of it is served under its handle and takes no room");
    report_vfx_omissions(registrations(), "synthetic final omission");
    check(fault("other.mod", k, "synthetic") && logged(0, "<unknown> owner 100 resource " + key_str(k), "synthetic"), "one the game's list leaves out is reported for both owners");
    const KilnAssetKey kk = ak(k);
    check(op_resource_remove(101, &kk) == KILN_OK && handle(k) == h && by_handle(h) == "TWO-LONGER", "it gone, the first owner's is served again");
    g_fake_vfx_readable = false;
    check(put(100, k, "REFUSED", 0) == KILN_ERR_UNAVAILABLE && handle(k) == h && by_handle(h) == "TWO-LONGER", "a refused second put leaves the first as it is");
    g_fake_vfx_readable = true;
    check(put(100, vk(1), "STOCK-1", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(100, vk(1), "STOCK-2", KILN_ASSET_PUT_NEW) == KILN_OK && by_handle(1) == "STOCK-2",
          "an override of a game VFX put again as new stays this owner's");
    op_revert_owner(100);
    check(by_handle(h) == "<not served>" && read(k) == "<result 2>" && read(vk(1)) == "STOCK" && listed().size() == 1575, "its owner gone, the game has its own list back");
}
// A mod's effects, `n` of them from key `first`, put as the cooker puts them. Returns how many kiln.assets took.
uint32_t mod_effects(const std::string& mod, uint32_t first, uint32_t n, KilnOwner owner = 200) {
    uint32_t ok = 0;
    for (uint32_t i = 0; i < n; ++i) ok += named_put(owner, vk(first + i), mod) == KILN_OK;
    return ok;
}
size_t listed_of(const std::vector<Key>& keys, uint32_t first, uint32_t n) {
    const VfxKeys present(keys.begin(), keys.end());
    size_t found = 0;
    for (uint32_t i = 0; i < n; ++i) found += present.count(vk(first + i));
    return found;
}
size_t lines(const std::string& text) {
    std::lock_guard lock(g_log_mu);
    size_t n = 0;
    for (const std::string& l : g_log) n += l.find(text) != std::string::npos;
    return n;
}
// An ordinary start: the game's own table, which kiln.vfx does not read back (expand_runtime.h). Nothing waits for a live number.
void ordinary() {
    const VfxListing listing = vfx_listing();
    check(listing.capacity == 2048 && listing.final, "the game's own table is settled without a live reading");
    check(mod_effects("mod.a", 20000, 473) == 473 && mod_effects("mod.b", 30000, 1) == 0, "2048 - 1575 = 473 new effects are admitted, and no more");
    g_S = 1; on_resource_system_ready(1);
    check(hook_list().size() == 2048 && listed().size() == 2048 && !lines("not loaded"), "and exactly those are listed");
}
// The admission limit is 4096 but the game's table has not been read: never more than the stock number is listed.
void listed_stock() {
    check(op_vfx_set_capacity(100, 4096) == KILN_OK, "kiln.vfx records the larger table");
    check(mod_effects("mod.a", 20000, 300) == 300 && mod_effects("mod.b", 30000, 300) == 300, "both mods are admitted");
    g_S = 1; on_resource_system_ready(1);
    auto keys = hook_list();
    check(keys.size() == 1875 && listed_of(keys, 20000, 300) == 300 && listed_of(keys, 30000, 300) == 0 && listed().size() == 1875,
          "without a live reading the list stays within 2048, by whole mods");
    check(kiln::boot::g_faults.empty() && !lines("not loaded"), "nothing is reported while the table's size is not known");
    check(op_vfx_set_live_capacity(100, 4096) == KILN_OK, "the live reading arrives");
    keys = hook_list();
    check(keys.size() == 2175 && listed_of(keys, 30000, 300) == 300 && listed().size() == 2175 && kiln::boot::g_faults.empty(),
          "the next list holds every mod");
}
// A dedicated server has no effect table: it takes what its clients can have.
void server() {
    check(vfx_start_capacity(true, 0) == 2048 && vfx_start_capacity(true, 2048) == 2048 && vfx_start_capacity(true, 4096) == 4096,
          "a client: the number in the game's code, else the stock one");
    check(vfx_start_capacity(false, 0) == 4096, "a server: the larger table's");
    check(mod_effects("mod.a", 20000, 2522) == 2521 && budget().capacity == 4096, "2521 effects are admitted beside the game's 1575");
}
void live_full() {
    check(op_vfx_set_live_capacity(0, 4096) == KILN_ERR_INVALID_ARGUMENT && op_vfx_set_live_capacity(100, 0) == KILN_ERR_INVALID_ARGUMENT &&
              op_vfx_set_live_capacity(100, 4097) == KILN_ERR_INVALID_ARGUMENT,
          "the live reading is 1..4096 from a real owner");
    check(op_vfx_set_capacity(100, 4096) == KILN_OK && mod_effects("mod.a", 20000, 2000) == 2000 && mod_effects("mod.b", 30000, 530) == 521,
          "4096 - 1575 = 2521 new effects are admitted");
    check(op_vfx_set_live_capacity(100, 4096) == KILN_OK, "the game's table holds 4096");
    g_S = 1; on_resource_system_ready(1);
    check(hook_list().size() == 4096 && listed().size() == 4096 && kiln::boot::g_faults.empty(), "exactly 4096 are listed");
}
// The larger table was admitted but the game's holds 2048: every original stays, mods go in whole or not at all.
void trim() {
    vfx_required_mods({"mod.req"});
    check(op_vfx_set_capacity(100, 4096) == KILN_OK, "kiln.vfx records the larger table");
    check(mod_effects("mod.a", 20000, 300) == 300 && mod_effects("mod.b", 30000, 200) == 200 &&
              mod_effects("mod.c", 40000, 100) == 100 && mod_effects("mod.req", 50000, 50) == 50,
          "four mods are admitted, the required one last");
    check(op_vfx_set_live_capacity(100, 2048) == KILN_OK, "the game's table holds 2048");
    g_S = 1; on_resource_system_ready(1);
    const auto keys = hook_list();
    check(keys.size() == 2025 && listed_of(keys, 1, 1575) == 1575, "every original stays listed");
    check(listed_of(keys, 50000, 50) == 50 && listed_of(keys, 20000, 300) == 300 && listed_of(keys, 30000, 200) == 0 &&
              listed_of(keys, 40000, 100) == 100,
          "the required mod first, then by the order of the puts; a mod that does not fit is skipped and a smaller one still goes in");
    check(lines("assets: mod.b: 200 effect(s) not loaded: the game's effect table has room for 473 and 23 are left. The rest of the mod works.") == 1 &&
              lines("not loaded") == 1 && !lines("refused"),
          "one line for the left-out mod, none per effect");
    check(kiln::boot::g_faults.size() == 1 && fault("mod.b", vk(30000), "200 effect(s) not loaded"),
          "only the left-out mod is reported to kiln.boot, once: the core writes a line per report");
    hook_list(); listed();
    check(lines("not loaded") == 1 && kiln::boot::g_faults.size() == 1, "and only once");
}
// Another mod's overrides of a mod's effects: the places stay with the mod that made them, so neither the mods' order nor which mod is
// left out changes, and both mods hear of a left-out one, one line each.
void trim_overridden() {
    check(op_vfx_set_capacity(100, 4096) == KILN_OK, "kiln.vfx records the larger table");
    check(mod_effects("mod.a", 20000, 300) == 300 && mod_effects("mod.b", 30000, 200) == 200, "two mods are admitted");
    for (uint32_t i = 0; i < 3; ++i)
        check(named_put(201, vk(30000 + i), "mod.over", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a third overrides three effects of the second");
    check(named_put(201, vk(20000), "mod.over", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && budget().reserved == 500, "and one of the first; no more room is taken");
    check(op_vfx_set_live_capacity(100, 2048) == KILN_OK, "the game's table holds 2048");
    g_S = 1; on_resource_system_ready(1);
    const auto keys = hook_list();
    check(keys.size() == 1875 && listed_of(keys, 20000, 300) == 300 && listed_of(keys, 30000, 200) == 0,
          "the first mod is listed whole, the overridden effect with it; the second is left out whole");
    check(lines("assets: mod.b: 200 effect(s) not loaded: the game's effect table has room for 473 and 173 are left.") == 1 &&
              lines("assets: mod.over: 3 override(s) of another mod's effects not loaded, as that mod's are not: ") == 1 && lines("not loaded") == 2,
          "one line for the mod left out and one for the mod with overrides of it");
    check(kiln::boot::g_faults.size() == 2 && fault("mod.b", vk(30000), "200 effect(s) not loaded") && fault("mod.over", vk(30000), "3 override(s)"),
          "each is reported to kiln.boot once");
    hook_list(); listed();
    check(lines("not loaded") == 2 && kiln::boot::g_faults.size() == 2, "and only once");
}
// The same with a chain (two mods over one effect) and with the mod's own code over an effect Kiln built from its files, which is another
// owner of the same mod: that mod is not told of "another mod's effects".
void trim_overridden_chain() {
    set_owner_names([](KilnOwner o) {
        OwnerNameRec r;
        if (o == 202) r.mod = "mod.b";
        return r;
    });
    check(op_vfx_set_capacity(100, 4096) == KILN_OK, "kiln.vfx records the larger table");
    check(named_put(201, vk(30000), "mod.over", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "an override comes before the effect it is of");
    check(mod_effects("mod.a", 20000, 300) == 300 && mod_effects("mod.b", 30000, 200) == 200, "two mods are admitted");
    check(named_put(203, vk(30000), "mod.last", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "a third mod overrides the same effect");
    for (uint32_t i = 0; i < 2; ++i)
        check(put(202, vk(30000 + i), "OWN CODE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "the mod's own code overrides two of its effects");
    check(budget().reserved == 500, "no more room is taken");
    check(op_vfx_set_live_capacity(100, 2048) == KILN_OK, "the game's table holds 2048");
    g_S = 1; on_resource_system_ready(1);
    const auto keys = hook_list();
    check(keys.size() == 1875 && listed_of(keys, 20000, 300) == 300 && listed_of(keys, 30000, 200) == 0, "the overridden mod is left out whole, and only it");
    check(lines("assets: mod.b: 200 effect(s) not loaded: ") == 1 && lines("assets: mod.over: 1 override(s) of another mod's effects") == 1 &&
              lines("assets: mod.last: 1 override(s) of another mod's effects") == 1 && lines("not loaded") == 3,
          "one line for the mod and one for each other mod over it; none for its own code");
    check(kiln::boot::g_faults.size() == 3, "and as many reports to kiln.boot");
    hook_list(); listed();
    check(lines("not loaded") == 3, "and only once");
    set_owner_names(nullptr);
}
struct Room {
    uint32_t answer = 4096;
    std::atomic<uint32_t> calls{0};
    uint32_t need = 0;
    bool unlocked = false;
};
uint32_t KILN_CALL room_request(void* user, uint32_t need) {
    Room& r = *static_cast<Room*>(user);
    ++r.calls;
    r.need = need;
    // The answer may take a while and may ask the store: nothing of the store is locked meanwhile.
    auto other = std::async(std::launch::async, [] {
        KilnAssetsVfxBudget b{sizeof b, 0, 0, 0};
        return op_vfx_budget(&b) == KILN_OK;
    });
    r.unlocked = other.wait_for(std::chrono::seconds(5)) == std::future_status::ready && other.get();
    std::this_thread::sleep_for(std::chrono::milliseconds(50));  // other puts arrive meanwhile
    return r.answer;
}
void room(uint32_t answer) {
    static Room r;
    r.answer = answer;
    check(op_vfx_set_room_request(0, &room_request, &r) == KILN_ERR_INVALID_ARGUMENT &&
              op_vfx_set_room_request(100, &room_request, &r) == KILN_OK,
          "kiln.vfx registers its answer");
    check(mod_effects("mod.a", 20000, 473) == 473 && !r.calls, "nothing is asked while the stock table is enough");
    std::atomic<uint32_t> ok{0};
    std::vector<std::thread> threads;
    for (uint32_t t = 0; t < 4; ++t) threads.emplace_back([&, t] { ok += named_put(200, vk(30000 + t), "mod.a") == KILN_OK; });
    for (auto& t : threads) t.join();
    check(r.calls == 1 && r.need == 2049 && r.unlocked, "asked once, for the 474th effect, with no store lock held");
    if (answer == 4096) {
        check(ok == 4 && budget().capacity == 4096, "every put that waited for the answer is admitted");
        check(mod_effects("mod.b", 40000, 2100) == 2521 - 477 && r.calls == 1, "up to 4096, without asking again");
    } else {
        check(ok == 0 && budget().capacity == 2048, "still 2048: refused as before");
        check(named_put(200, vk(40000), "mod.b") == KILN_ERR_UNAVAILABLE && r.calls == 1, "and not asked again");
        check(logged(0, "owner 200 resource", "VFX capacity exhausted"), "the refusal says why");
    }
}
void room_copies() {
    static Room r;
    check(op_vfx_set_room_request(100, &room_request, &r) == KILN_OK, "registered");
    check(store_vfx_need_room(473) == 2048 && !r.calls, "there is room for 473 copies");
    check(store_vfx_need_room(474) == 4096 && r.calls == 1 && r.need == 2049 && r.unlocked, "copies request the larger table");
    uint32_t bytes = 0;
    store_vfx_data_notify({"mod"}, {"one"}, 256);
    store_vfx_set_data_sink([](KilnStr, KilnStr, uint32_t size, void* user) { *static_cast<uint32_t*>(user) += size; }, &bytes);
    store_vfx_data_notify({"mod"}, {"two"}, 1024);
    store_vfx_set_data_sink(nullptr, nullptr);
    check(bytes == 1280, "reports both early and late copies exactly once");
}
// The copies are counted before the game's resources start and put only then: an effect that is put in between must not take
// their places while the larger table can still be had.
void room_copies_first() {
    static Room r;
    check(op_vfx_set_room_request(100, &room_request, &r) == KILN_OK, "registered");
    check(store_vfx_need_room(10) == 2048 && !r.calls, "there is room for 10 copies");
    check(mod_effects("mod.a", 20000, 463) == 463 && !r.calls, "and for 463 effects beside them");
    check(named_put(200, vk(30000), "mod.a") == KILN_OK && r.calls == 1 && r.need == 2049 && budget().capacity == 4096,
          "one more effect asks for the larger table: the copies' places are not free");
    g_S = 1; on_resource_system_ready(1);
    check(mod_effects("mod.copies", 40000, 10) == 10, "every copy has its place once the resources are up");
}
void room_late() {
    static Room r;
    check(op_vfx_set_room_request(100, &room_request, &r) == KILN_OK, "registered");
    g_S = 1; on_resource_system_ready(1);
    check(mod_effects("mod.a", 20000, 474) == 473 && !r.calls && budget().capacity == 2048,
          "once the game's resources started the table cannot grow: nothing is asked");
}
void room_revoked() {
    static Room r;
    check(op_vfx_set_room_request(100, &room_request, &r) == KILN_OK, "registered");
    store_owner_retired(100); store_drain_retired();
    while (!store_cleanup_idle()) std::this_thread::yield();
    check(mod_effects("mod.a", 20000, 474) == 473 && !r.calls, "a revoked owner's answer is not asked");
    check(op_vfx_set_room_request(100, &room_request, &r) == KILN_ERR_REVOKED, "nor registered again");
}
// The kept set of held keys follows removals, refusals at the bind and the game's own list.
void held() {
    check(mod_effects("mod.a", 20000, 473) == 473 && mod_effects("mod.b", 30000, 1) == 0, "the stock table is full");
    const KilnAssetKey k = ak(vk(20000));
    check(op_resource_remove(200, &k) == KILN_OK && mod_effects("mod.b", 30000, 1) == 1 && budget().reserved == 473,
          "a removed addition gives its slot back");
    g_game[vk(11000)] = {11000, "FOREIGN"};
    g_game[vk(11001)] = {11001, "FOREIGN"};
    g_S = 1; on_resource_system_ready(1);
    check(listed().size() == 2048 && mod_effects("mod.c", 40000, 1) == 0, "two waiting additions are refused at the bind: full");
    g_game.erase(vk(11000));
    check(mod_effects("mod.c", 40000, 1) == 1 && mod_effects("mod.c", 40001, 1) == 0,
          "the game's own list is followed: one slot is free again");
}
void unknown(const std::filesystem::path& path) {
    vfx_preflight_start(std::filesystem::path(path.string() + ".missing").wstring(), 2048);
    KilnAssetsVfxBudget b{sizeof b, 99, 99, 99};
    check(op_vfx_budget(&b) == KILN_ERR_UNAVAILABLE && b.capacity == 99, "unknown census budget fails closed without inventing counts");
    check(put(100, vk(10000), "NEW", 0) == KILN_ERR_UNAVAILABLE, "unknown census refuses boot ANY additions");
    check(put(100, vk(1), "OVERRIDE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "explicit stock override remains usable without census");
    g_S = 1; on_resource_system_ready(1);
    check(read(vk(1)) == "OVERRIDE", "stock resource survives census failure");
    check(put(101, vk(2), "ANY", 0) == KILN_OK && read(vk(2)) == "ANY", "proven stock ANY replacement remains usable after ResourceInit");
}
void capacity() {
    KilnAssetsVfxBudget small{15, 9, 9, 9};
    check(op_vfx_budget(&small) == KILN_ERR_INVALID_ARGUMENT && small.capacity == 9 &&
              op_vfx_budget(nullptr) == KILN_ERR_INVALID_ARGUMENT, "budget checks its size and pointer");
    check(budget().capacity == 1576, "stock sigdb capacity may differ from 2048");
    check(op_vfx_set_capacity(100, 8192) == KILN_ERR_INVALID_ARGUMENT && op_vfx_set_capacity(0, 4096) == KILN_ERR_INVALID_ARGUMENT,
          "capacity setter permits only 2048/4096 and a nonzero owner");
    check(op_vfx_set_capacity(100, 4096) == KILN_OK && budget().capacity == 4096,
          "boot setter records an installed 4096 capacity");
    check(op_vfx_set_capacity(100, 2048) == KILN_OK && budget().capacity == 2048, "boot setter can record stock 2048");
    g_S = 1;
    check(op_vfx_set_capacity(100, 4096) == KILN_ERR_UNAVAILABLE, "S present rejects capacity changes before ready callback");
    g_S = 0; on_resource_system_ready(0);
    check(op_vfx_set_capacity(100, 4096) == KILN_ERR_UNAVAILABLE && budget().capacity == 2048,
          "resources-ready started rejects capacity changes even without S");
    check(store_note_resource_system(1) && !store_note_resource_system(2) && g_S.load() == 1,
          "first resource-system publication is serialized with the capacity gate");
}
void concurrent() {
    g_S = 1; on_resource_system_ready(1);
    std::atomic<unsigned> accepted{0}, refused{0};
    std::vector<std::thread> threads;
    for (uint32_t t = 0; t < 8; ++t)
        threads.emplace_back([&, t] {
            for (uint32_t i = 0; i < 20; ++i) {
                const auto r = put(100 + t, vk(10000 + t * 20 + i), "LATE", 0);
                accepted += r == KILN_OK; refused += r == KILN_ERR_UNAVAILABLE;
            }
        });
    for (auto& t : threads) t.join();
    check(accepted == 25 && refused == 135 && listed().size() == 1600,
          "concurrent late ANY puts atomically share exactly the remaining 25 slots");
}
void metadata(const std::filesystem::path& path) {
    auto b = archive(); VfxKeys keys; std::string why;
    check(read_vfx_census(path, &keys, &why) && keys.size() == 1575 && keys.count(vk(1)) && keys.count(vk(1575)),
          "ordered bundle reads original keys and deduplicates stock aliases");
    auto bad = b; word(bad, 0x64, 0xffffffff); write(path, bad);
    check(!read_vfx_census(path, &keys, &why) && keys.empty(), "oversized key metadata rejected before allocation");
    bad = b; word(bad, 0x84, 3); write(path, bad);
    check(!read_vfx_census(path, &keys, &why), "mismatched parallel bundle tables rejected");
    bad = b; word(bad, 0x3c, 1); write(path, bad);
    check(!read_vfx_census(path, &keys, &why), "bundle order range past end rejected");
    bad = b; uint32_t off; std::memcpy(&off, bad.data() + 0x38, 4); word(bad, 0x38 + off + 4, 0xffffffff); write(path, bad);
    check(!read_vfx_census(path, &keys, &why), "invalid ordered key index rejected");
    bad = b; bad.resize(bad.size() - 1); write(path, bad);
    check(!read_vfx_census(path, &keys, &why), "truncated metadata rejected");
}
#endif
}  // namespace

int main(int argc, char** argv) {
    if (argc != 3) return 2;
    KilnApi api{}; api.log = &log_line; g_api = &api;
    stock();
    const std::string mode = argv[1];
    const std::filesystem::path path = argv[2];
#ifndef KILN_ASSETS_VFX_BASELINE
    if (mode != "unknown") start(path, mode == "boundary-any" || mode == "boundary-new" ? 2048 :
                                          mode == "originals" ? 1575 : mode == "concurrent" ? 1600 :
                                          mode == "provenance-final" ? 1579 : mode == "own-override" ? 1577 : mode == "server" ? vfx_start_capacity(false, 0) :
                                          mode == "ordinary" || mode == "listed-stock" || mode == "live-full" || mode == "trim" || mode.rfind("trim-overridden", 0) == 0 || mode == "held" ||
                                                  mode.rfind("room", 0) == 0 ? 2048 : 1576);
#endif
    if (mode == "boundary-any" || mode == "boundary-new") boundary(mode == "boundary-any" ? 0 : KILN_ASSET_PUT_NEW);
#ifndef KILN_ASSETS_VFX_BASELINE
    else if (mode == "retry") retries();
    else if (mode == "originals") originals();
    else if (mode == "actual") actual_enumeration();
    else if (mode == "bind") bind_fallout(true);
    else if (mode == "bind-unreadable") bind_fallout(false);
    else if (mode == "own-override") own_override();
    else if (mode == "unknown") unknown(path);
    else if (mode == "capacity") capacity();
    else if (mode == "concurrent") concurrent();
    else if (mode == "metadata") metadata(path);
    else if (mode == "provenance-bind") provenance_bind();
    else if (mode == "provenance-final") provenance_final();
    else if (mode == "provenance-unreadable") provenance_unreadable();
    else if (mode == "provenance-retry") provenance_retry();
    else if (mode == "ordinary") ordinary();
    else if (mode == "listed-stock") listed_stock();
    else if (mode == "live-full") live_full();
    else if (mode == "server") server();
    else if (mode == "trim") trim();
    else if (mode == "trim-overridden") trim_overridden();
    else if (mode == "trim-overridden-chain") trim_overridden_chain();
    else if (mode == "room") room(4096);
    else if (mode == "room-copies") room_copies();
    else if (mode == "room-copies-first") room_copies_first();
    else if (mode == "room-stock") room(2048);
    else if (mode == "room-late") room_late();
    else if (mode == "room-revoked") room_revoked();
    else if (mode == "held") held();
#endif
    else return 2;
    std::printf("assets.vfx-preflight %s: %d passed, %d failed\n", mode.c_str(), g_pass, g_fail);
    return g_fail ? 1 : 0;
}
