#!/usr/bin/env bash
# Builds and runs kiln.assets' host test: the real store (store.cpp, catalog.cpp, util.cpp) with the game faked at the calls hooks.cpp
# makes for it, on the pin (KILN_ASSET_PUT_PIN), the player graph's reservation, blob provenance and the content blob catalog
# (PASS assets.catalog-snapshot), and a native owner the core revokes without revert_owner (PASS assets.revoked-owner-cleanup).
# No game, no Wine.
#   native/services/assets/tests/run.sh
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
: "${KILN_OUT:=$here/../../../build}"
out=$KILN_OUT/assets-host-test
mkdir -p "$out"
# Each program is a job of its own, up to $PIPE_CORES side by side (core/tests/par.sh). The checks of the sources' text stay in order here,
# each before the job whose extracted file it guards.
. "$here/../../../core/tests/par.sh"

# The service's header is C: it compiles as C11.
printf '#include <stddef.h>\n#include "services/kiln_assets.h"\n#include "services/kiln_assets_vfx.h"\n_Static_assert(KILN_ASSET_PUT_PIN == 4, "KILN_ASSET_PUT_PIN");\n_Static_assert(KILN_ASSET_PUT_GAME_LAYOUT == 8, "KILN_ASSET_PUT_GAME_LAYOUT");\n_Static_assert(sizeof(KilnBlobCatalogInfo) == 32, "info");\n_Static_assert(sizeof(KilnBlobCatalogEntry) == 48, "entry");\n_Static_assert(sizeof(KilnAssetsVfxBudget) == 16, "vfx budget");\n_Static_assert(offsetof(KilnAssetsApi, texture_rgba) == offsetof(KilnAssetsApi, blob_catalog_close) + sizeof(void*), "texture_rgba appended");\n_Static_assert(offsetof(KilnAssetsApi, texture_rgba) == 216 && offsetof(KilnAssetsApi, blob_read_resident) == 224, "x64 layout");\n_Static_assert(sizeof(KilnLoadedInfo) == 24 && offsetof(KilnLoadedInfo, bytes) == 16, "loaded info");\n_Static_assert(offsetof(KilnAssetsApi, loaded_snapshot) == 232 && offsetof(KilnAssetsApi, loaded_list) == 240 && offsetof(KilnAssetsApi, loaded_scalar_compare_exchange) == 248, "x64 layout, loaded resources appended");\n_Static_assert(offsetof(KilnAssetsApi, loaded_scalar_compare_exchange_named) == 256 && offsetof(KilnAssetsApi, loaded_write_records) == 264, "x64 layout, named loaded writes appended");\n_Static_assert(offsetof(KilnAssetsApi, registry_json) == 272 && offsetof(KilnAssetsApi, ref_declare) == 280 && offsetof(KilnAssetsApi, ref_remove) == 288 && sizeof(KilnAssetsApi) == 296, "x64 layout, the asset registry appended");\n_Static_assert(sizeof(KilnLoadedWriteRecord) == 336 && offsetof(KilnLoadedWriteRecord, writer) == 80 && offsetof(KilnLoadedWriteRecord, field) == 208 && KILN_LOADED_WRITE_NAME_MAX == 127 && KILN_LOADED_WRITE_PLACES == 16384, "write record");\n' |
  gcc -std=c11 -Wall -Wextra -pedantic -fsyntax-only -I"$here/../../../core/abi" -x c -
echo "PASS kiln_assets.h compiles as C11"

# The dump entry point with fake file handles and resource reads.
sed -n -e '/^KilnResult dump(/,/^}/p' -e '/^KilnResult KILN_CALL t_dump(/,/^}/p' "$here/../assets.cpp" > "$out/dump.inc"
t_dump() {
g++ -std=c++20 -O1 -g -Wall -Wextra -D_GLIBCXX_ASSERTIONS -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here/.." -I"$here/../../../core/abi" -I"$out" "$here/test_dump.cpp" "$here/../util.cpp" -o "$out/test_dump"
"$out/test_dump"
}
par dump t_dump

# Compile the production index-copy function with only its game-memory seams replaced.
sed -n '/^GameIndex game_index_keys(/,/^std::string game_container_path/p' "$here/../hooks.cpp" | sed '$d' > "$out/catalog_index.inc"
t_catalog_index() {
g++ -std=c++20 -O1 -g -Wall -Wextra -I"$here/platform" -I"$here/.." \
  -I"$here/../../../core/abi" -I"$out" "$here/test_catalog_index.cpp" -o "$out/test_catalog_index" -pthread
"$out/test_catalog_index"
}
par catalog_index t_catalog_index

# KR-KZRX: the production hk_GetProcAddress (the game's I/O ring lookups are not found, so Windows 11 reads Kiln's container
# through the ReadFile + IOCP queue Kiln answers), and install_content_hooks puts it in the game's GetProcAddress import slot.
sed -n '/^FARPROC WINAPI hk_GetProcAddress(/,/^}/p' "$here/../hooks.cpp" > "$out/ioring_gate.inc"
sed -n '/^bool ring_here(/,/^}/p' "$here/../assets.cpp" > "$out/ring_here.inc"
[ -s "$out/ioring_gate.inc" ] || { echo "FAIL ioring.hook: hooks.cpp has no hk_GetProcAddress"; exit 1; }
grep -qF 'patch_iat("KERNEL32.dll", "GetProcAddress", reinterpret_cast<void*>(&hk_GetProcAddress))' "$here/../hooks.cpp" ||
  { echo "FAIL ioring.install: install_content_hooks does not patch the game's GetProcAddress import"; exit 1; }
echo "PASS ioring.install: install_content_hooks patches the game's GetProcAddress import"
# review-3129: only a start whose content path is on keeps the game off the ring. The GetProcAddress patch comes after the
# KfcContentMap and AsyncIoCreate hooks are in, so a start where one of them is refused (content off) keeps the game's I/O ring.
content_body=$(sed -n '/^bool install_content_hooks(/,/^}/p' "$here/../hooks.cpp")
hooks_line=$(grep -n 'gf::assets::asyncIoCreate::override_fn' <<<"$content_body" | head -1 | cut -d: -f1)
gate_line=$(grep -n 'patch_iat("KERNEL32.dll", "GetProcAddress"' <<<"$content_body" | head -1 | cut -d: -f1)
[ -n "$hooks_line" ] && [ -n "$gate_line" ] && [ "$gate_line" -gt "$hooks_line" ] ||
  { echo "FAIL ioring.content-off: install_content_hooks patches GetProcAddress (line ${gate_line:-none}) before the content hooks are in (line ${hooks_line:-none})"; exit 1; }
echo "PASS ioring.content-off: the GetProcAddress patch only follows the KfcContentMap and AsyncIoCreate hooks (content off keeps the I/O ring)"
t_ioring_gate() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/.." -I"$here/../../../third_party" -I"$out" \
  "$here/test_ioring_gate.cpp" -o "$out/test_ioring_gate"
"$out/test_ioring_gate"
}
par ioring_gate t_ioring_gate
# 0.2.0-dev.33.4: kiln.log's startup line comes from ioring_gate_install_line (tested above) and never says "kept off" before the
# decision; every log line of the decision (ioring_decide_now's switch) starts with KA_IORING_DECISION, so the decision is one
# findable line. (assets.cpp is not compiled here: it is the whole service, so this reads it as text, as the checks above do.)
decide_body=$(sed -n '/^void ioring_decide_now() {/,/^}/p' "$here/../assets.cpp")
[ -n "$decide_body" ] || { echo "FAIL ioring.decision-line: assets.cpp has no ioring_decide_now"; exit 1; }
bare=$(grep -E '^[[:space:]]*LOG[IW]\(' <<<"$decide_body" | grep -vF 'LOGW(KA_IORING_DECISION' | grep -vF 'LOGI(KA_IORING_DECISION' || true)
[ -z "$bare" ] || { echo "FAIL ioring.decision-line: a decision log line does not start with KA_IORING_DECISION: $bare"; exit 1; }
[ "$(grep -cF 'KA_IORING_DECISION' <<<"$decide_body")" -ge 10 ] ||
  { echo "FAIL ioring.decision-line: ioring_decide_now's switch lost log lines"; exit 1; }
# the failure line (ioring_decide) is the decision's line too, and says what the start does (the disk file may be in use)
fail_body=$(sed -n '/^void ioring_decide() {/,/^}/p' "$here/../assets.cpp")
[ -n "$fail_body" ] && ! grep -E '^[[:space:]]*LOG[IW]\(' <<<"$fail_body" | grep -vqF 'LOGW(KA_IORING_DECISION "failed' &&
  grep -qF 'disk_committed ?' <<<"$(sed -n '/LOGW(KA_IORING_DECISION "failed/,/;$/p' <<<"$fail_body")" ||
  { echo "FAIL ioring.decision-line: ioring_decide's failure line does not start with KA_IORING_DECISION or ignores the disk file"; exit 1; }
echo "PASS ioring.decision-line: every I/O ring decision line starts with KA_IORING_DECISION"
kmain=$(sed -n '/^extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(/,/^}/p' "$here/../assets.cpp")
grep -qF 'ioring_gate_install_line(ioring_gate_on())' <<<"$kmain" && ! grep -qF 'kept off' <<<"$kmain" ||
  { echo "FAIL ioring.startup-line: kiln_plugin_main does not log ioring_gate_install_line, or still says the game is kept off the ring"; exit 1; }
echo "PASS ioring.startup-line: kiln_plugin_main logs the hook state (decision pending), not a decision"

# mel-1211b: only the open of Kiln's container that joins the completion port is answered, and a handle the game closes is
# forgotten (the production IAT hooks over a fake KERNEL32), and install_content_hooks puts hk_CloseHandle in the import.
sed -n '/^bool same_path(/,/^\/\/ Same technique as kiln.ui/p' "$here/../hooks.cpp" | sed '$d' > "$out/container_handle.inc"
grep -q '^BOOL WINAPI hk_CloseHandle(' "$out/container_handle.inc" || { echo "FAIL container.hook: hooks.cpp has no hk_CloseHandle"; exit 1; }
grep -qF 'patch_iat("KERNEL32.dll", "CloseHandle", reinterpret_cast<void*>(&hk_CloseHandle))' "$here/../hooks.cpp" ||
  { echo "FAIL container.install: install_content_hooks does not patch the game's CloseHandle import"; exit 1; }
echo "PASS container.install: install_content_hooks patches the game's CloseHandle import"
t_container_handle() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$out" \
  "$here/test_container_handle.cpp" -o "$out/test_container_handle"
"$out/test_container_handle"
}
par container_handle t_container_handle

t_container_disk() {
# dev.33 assets.disk_container: Kiln's content container as a real file the game's I/O ring reads (container_disk.h): byte
# comparisons over a fake file (a full disk, a short write, a bad read-back) and a real temporary file, random 16 KiB steps,
# offsets past 4 GiB and 2^48, the per-process names and the start-up sweep.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/.." \
  "$here/test_container_disk.cpp" -o "$out/test_container_disk"
"$out/test_container_disk" "$out/container-disk-scratch"
}
par container_disk t_container_disk

# AsyncIoCreate override: appends Kiln's container, restores cfg->paths/count, and retries downstream of it if refused.
sed -n '/^struct IoPath {/,/^\/\/ IAT hooks:/p' "$here/../hooks.cpp" | sed '$d' > "$out/io_create.inc"
t_io_create() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../third_party" -I"$out" \
  "$here/test_io_create.cpp" "$here/../../../core/src/services/game_functions_core.cpp" -o "$out/test_io_create" -pthread
"$out/test_io_create"
}
par io_create t_io_create

t_iat_reassert() {
# 0.2.0-dev.33.13: Ultimate ASI Loader loaded before Kiln writes Windows' own CreateFileW / GetProcAddress back over Kiln's
# import hooks (cooked mod models invisible). The slot decision (iat_reassert.h: Ours, PutBack, Foreign; a foreign or null
# slot is never written), then the production code's shape: on_io_create_override checks Kiln's import slots exactly once
# for the kfc queue, before every call of the game's AsyncIoCreate (the other queues' pass-through excepted), and
# reassert_content_imports checks the five slots install_content_hooks hooks (CloseHandle and GetProcAddress where it did).
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  "$here/test_iat_reassert.cpp" -o "$out/test_iat_reassert"
"$out/test_iat_reassert"
}
par iat_reassert t_iat_reassert
io_body=$(sed -n '/^void on_io_create_override(/,/^}/p' "$here/../hooks.cpp")
reassert_at=$(grep -n 'reassert_content_imports()' <<<"$io_body" | cut -d: -f1 || true)
other_start=$(grep -n '^    if (!kfc) {$' <<<"$io_body" | head -1 | cut -d: -f1 || true)
other_end=$(awk -v s="${other_start:-0}" 'NR > s && /^    }$/ { print NR; exit }' <<<"$io_body")
[ "$(grep -c 'reassert_content_imports()' <<<"$io_body" || true)" = 1 ] && [ -n "$other_start" ] && [ -n "$other_end" ] &&
  [ "$reassert_at" -gt "$other_end" ] ||
  { echo "FAIL assets.reassert-order: on_io_create_override does not check Kiln's import slots exactly once, after the other queues' pass-through (line ${reassert_at:-none})"; exit 1; }
calls=0
for l in $(grep -n 'call_original()' <<<"$io_body" | cut -d: -f1 || true); do
  calls=$((calls + 1))
  if [ "$l" -gt "$other_start" ] && [ "$l" -lt "$other_end" ]; then continue; fi
  [ "$l" -gt "$reassert_at" ] ||
    { echo "FAIL assets.reassert-order: line $l of on_io_create_override calls the game's AsyncIoCreate before reassert_content_imports (line $reassert_at)"; exit 1; }
done
[ "$calls" -ge 4 ] || { echo "FAIL assets.reassert-order: on_io_create_override lost its calls of the game's AsyncIoCreate ($calls)"; exit 1; }
echo "PASS assets.reassert-order: on_io_create_override checks Kiln's import slots once for the kfc queue, before each of its $((calls - 1)) calls of the game's AsyncIoCreate"
reassert_body=$(sed -n '/^ImportCheck reassert_content_imports() {/,/^}/p' "$here/../hooks.cpp")
for imp in CreateFileW CreateIoCompletionPort ReadFile CloseHandle GetProcAddress; do
  grep -qF "reassert_import<${imp}Fn>(\"$imp\", &hk_$imp, g_sys_$imp," <<<"$reassert_body" ||
    { echo "FAIL assets.reassert-slots: reassert_content_imports does not check the game's $imp import slot"; exit 1; }
  grep -qF "g_$imp = g_sys_$imp =" "$here/../hooks.cpp" ||
    { echo "FAIL assets.reassert-slots: install_content_hooks does not keep kernel32's own $imp (what a put-back slot holds)"; exit 1; }
done
grep -qF 'if (g_close_hook)' <<<"$reassert_body" && grep -qF 'if (g_ioring_gate)' <<<"$reassert_body" ||
  { echo "FAIL assets.reassert-slots: reassert_content_imports checks CloseHandle / GetProcAddress where Kiln did not hook them"; exit 1; }
echo "PASS assets.reassert-slots: reassert_content_imports checks the five slots install_content_hooks hooked, against kernel32's own functions"

# The two hooks.cpp lookups by handle, tested over the real store (KILN_ASSETS_HOOK_HANDLES).
sed -n '/^void on_data_before(/,/^void merge_by_type_out(/p' "$here/../hooks.cpp" | sed '$d' > "$out/hook_handles.inc"
grep -q '^void on_key_of_before(' "$out/hook_handles.inc" || { echo "FAIL assets.hook-handles: hooks.cpp has no on_key_of_before"; exit 1; }
t_store() {
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -DKILN_ASSETS_HOOK_HANDLES -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" -I"$out" \
  "$here/test_store.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" -o "$out/test_store" -pthread
# Resource bytes are never freed by design (the game keeps pointers into them): no leak check.
ASAN_OPTIONS=detect_leaks=0 "$out/test_store"
# The concurrent readers again with AddressSanitizer: here ReadGuard takes the game's path (no fence in a reader, the writer's
# barrier reaches every thread), which ThreadSanitizer below does not. A blob's copy freed under a reader is a use after free.
ASAN_OPTIONS=detect_leaks=0 "$out/test_store" --ebr-only
}
par store t_store

t_store_tsan() {
# Per-thread EBR ReadGuard, concurrent readers, short-lived exiting threads, and rapid snapshot reclamation under ThreadSanitizer.
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -fsanitize=thread \
  -I"$here/platform" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_store.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" -o "$out/test_store_tsan" -pthread
TSAN_OPTIONS=halt_on_error=1 "$out/test_store_tsan" --ebr-only
}
par store_tsan t_store_tsan

t_carry() {
# An override that keeps the game's layout follows the game's copy (carry.cpp, KILN_ASSET_PUT_GAME_LAYOUT): the trap where
# Kiln serves a copy and another writer changes the game's own (nyss-points), over the same store and fakes.
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_carry.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" \
  -o "$out/test_carry" -pthread
ASAN_OPTIONS=detect_leaks=0 "$out/test_carry"
}
par carry t_carry
t_carry_tsan() {
# the same under ThreadSanitizer: the poller's passes, carry_now, reads, puts and the thread-end cleanup share one lock
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -fsanitize=thread \
  -I"$here/platform" -I"$here" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_carry.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" \
  -o "$out/test_carry_tsan" -pthread
TSAN_OPTIONS=halt_on_error=1 "$out/test_carry_tsan"
}
par carry_tsan t_carry_tsan

t_registry() {
# The asset registry (registry.cpp over the same store and fakes, DESIGN 6.1): ids, layers with their owners, the served one,
# conflicts, references, registry.json's "assets" member.
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_registry.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" \
  -o "$out/test_registry" -pthread
ASAN_OPTIONS=detect_leaks=0 "$out/test_registry"
}
par registry t_registry

t_gate_binder() {
# kiln.assets as the Gate's asset binder (gate_binder.cpp) over the real Gate core (gate_core.cpp): the kind, layer writes,
# reads and the journal through the Gate, refusals, removal, the loaded scalars' journal and revert.
g++ -std=c++20 -O1 -g -Wall -Wextra -DKILN_ASSETS_CATALOG_TEST -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../core/src" -I"$here/../../../core/tests" \
  -I"$here/../../../third_party" "$here/test_gate_binder.cpp" "$here/../store.cpp" "$here/../carry.cpp" "$here/../catalog.cpp" "$here/../util.cpp" \
  "$here/../registry.cpp" "$here/../../vfx/cook/contenthash.cpp" "$here/../gate_binder.cpp" "$here/../../../core/src/services/gate_core.cpp" -o "$out/test_gate_binder" -pthread
ASAN_OPTIONS=detect_leaks=0 "$out/test_gate_binder"
}
par gate_binder t_gate_binder

t_vfx() {
KILN_OUT="$KILN_OUT" bash "$here/run_vfx.sh"
}
par vfx t_vfx

# The loaded-resource reads and the scalar compare-exchange (loaded.cpp: loaded_snapshot, loaded_list,
# loaded_scalar_compare_exchange) over a fake engine, gate and guard: ASan+UBSan for every case, TSan for readers on four
# threads beside a writer that changes the fake engine's index and bytes, and for four compare-exchange writers.
loaded_flags=(-std=c++20 -O1 -g -Wall -Wextra -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../engine/include")
t_loaded() {
g++ "${loaded_flags[@]}" -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  "$here/test_loaded.cpp" "$here/../loaded.cpp" -o "$out/test_loaded" -pthread
"$out/test_loaded"
}
par loaded t_loaded
t_loaded_tsan() {
g++ "${loaded_flags[@]}" -fsanitize=thread "$here/test_loaded.cpp" "$here/../loaded.cpp" -o "$out/test_loaded_tsan" -pthread
TSAN_OPTIONS=halt_on_error=1 "$out/test_loaded_tsan" --concurrent
}
par loaded_tsan t_loaded_tsan

t_cooktrust() {
# Which cooked files a game loads (cooktrust.cpp): SHA-256, the cook receipts, kiln.json's "cooked".
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/test_cooktrust.cpp" "$here/../cooktrust.cpp" -o "$out/test_cooktrust"
"$out/test_cooktrust" "$out/cooktrust-scratch"
}
par cooktrust t_cooktrust

t_texture_rgba() {
# A game texture's pixels as RGBA8 (texture_rgba.h, kiln_assets.h texture_rgba): resource layouts, the mip level, decoding.
# The vendored decoders and encoders are built once, without warnings (they are upstream code).
bc7=$here/../../../third_party/bc7enc
for f in bc7decomp rgbcx bc7enc; do
  [[ $out/$f.o -nt $bc7/$f.cpp ]] || g++ -std=c++20 -O1 -g -w -c "$bc7/$f.cpp" -o "$out/$f.o"
done
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/test_texture_rgba.cpp" "$out/bc7decomp.o" "$out/rgbcx.o" "$out/bc7enc.o" -o "$out/test_texture_rgba"
"$out/test_texture_rgba"
# A mod's PNG (image.cpp png_decode): one over 4096x4096 is refused by its header's size before it is decoded. In this job: it
# links the decoders built above.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/test_png_decode.cpp" "$here/../image.cpp" "$out/bc7decomp.o" "$out/rgbcx.o" "$out/bc7enc.o" -o "$out/test_png_decode"
"$out/test_png_decode"
}
par texture_rgba t_texture_rgba

# A resource entry's "patch" list (assets.cpp patch_resource, cut out like dump above): any patch that cannot be made leaves the
# resource out whole.
sed -n '/^template <class Read, class MadeHere, class Fail, class AddBlob>/,/^}/p' "$here/../assets.cpp" > "$out/patch_resource.inc"
[[ -s $out/patch_resource.inc ]] || { echo "patch_resource not found in assets.cpp" >&2; exit 1; }
t_patch_resource() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$out" -I"$here/../../../third_party" "$here/test_patch_resource.cpp" -o "$out/test_patch_resource"
"$out/test_patch_resource"
}
par patch_resource t_patch_resource

# The list of the looks' own models beside assets.json (assets.cpp append_own_looks, cut out like patch_resource above).
sed -n '/^template <class Exists, class Read, class MadeHere>/,/^}/p' "$here/../assets.cpp" > "$out/own_looks.inc"
[[ -s $out/own_looks.inc ]] || { echo "append_own_looks not found in assets.cpp" >&2; exit 1; }
t_own_looks() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$out" -I"$here/../../../third_party" "$here/test_own_looks.cpp" -o "$out/test_own_looks"
"$out/test_own_looks"
}
par own_looks t_own_looks

t_scan() {
# Reading a mod's files from its own folder, the portable half (scan.cpp): the identity scan, the alias verdict, the
# by-name check of the assets folder and below.
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/test_scan.cpp" "$here/../scan.cpp" "$here/../cooktrust.cpp" -o "$out/test_scan"
"$out/test_scan" "$out/scan-scratch"
}
par scan t_scan

t_svc_reader() {
# Where the resource service keeps its content reader comes from sigdb (assets/svc.reader, svc_reader_sigdb_test.py): the
# source and definition checks, and on read-only exe copies (KILN_SERVER_EXE / KILN_CLIENT_EXE, read as files, never run)
# the captured slot, ResourceInit's store and the lost capture.
python3 -I "$here/svc_reader_sigdb_test.py" ${KILN_SERVER_EXE:+--exe "$KILN_SERVER_EXE"} ${KILN_CLIENT_EXE:+--exe "$KILN_CLIENT_EXE"}
}
par svc_reader t_svc_reader
t_resource_room_sigdb() {
# The same for the area and the path in ResourceInit's settings (assets/init.area, assets/init.kfc).
python3 -I "$here/resource_room_sigdb_test.py" ${KILN_SERVER_EXE:+--exe "$KILN_SERVER_EXE"} ${KILN_CLIENT_EXE:+--exe "$KILN_CLIENT_EXE"}
}
par resource_room_sigdb t_resource_room_sigdb

# Production map publication, with a reader closed during the last external call.
sed -n '/^struct MapView {/,/^\/\/ ---- content: the async IO queue/p' "$here/../hooks.cpp" > "$out/disk_map.inc"
t_disk_map() {
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined \
  -I"$here/platform" -I"$here/.." -I"$here/../../../core/abi" -I"$out" "$here/test_disk_map.cpp" -o "$out/test_disk_map" -pthread
"$out/test_disk_map"
}
par disk_map t_disk_map

# Room for the game's resource data: the sums over a .kfc (healthy, at the limit, over it, damaged) and the change of the game's area.
t_resource_room() {
# Run the actual file open and settings change over the host's file and memory calls.
sed -n -e '/^int64_t g_init_area/,/^struct ProcessMemory final/{ /^struct ProcessMemory final/!p; }' \
  -e '/^struct InitArea {/,/^\/\/ ---- resources ---/p' "$here/../hooks.cpp" > "$out/resource_init.inc"
g++ -std=c++20 -O1 -g -Wall -Wextra -fsanitize=address,undefined -fno-sanitize-recover=undefined -I"$here/.." -I"$out" \
  "$here/test_resource_room.cpp" -o "$out/test_resource_room"
"$out/test_resource_room"
}
par resource_room t_resource_room
par_wait
