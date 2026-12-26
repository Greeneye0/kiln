#!/usr/bin/env bash
# The quest service's boot packs and authored bodies on the host, against fake Kiln services and a fake build: what
# compiles native_pack.cpp, bootpack.cpp and their companions. Its programs run side by side (core/tests/par.sh).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
. "$here/../../../core/tests/par.sh"
out=${KILN_OUT:?set KILN_OUT}/flame-host
mkdir -p "$out"
t_native_pack() {
# the boot build's stops (0.2.0-dev.29, contentstop): native_pack.cpp with fake Kiln services and a fake build; the texts
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/native_pack_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/native_pack_test"
ASAN_OPTIONS=detect_leaks=0 "$out/native_pack_test" "$out"
}
par native_pack t_native_pack
t_bodypack() {
# Fisher's portable body serializer: argument and finite-value boundaries (full roundtrips in tools/kfc/tests).
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" "$here/bodypack_test.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/bodypack_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bodypack_test"
}
par bodypack t_bodypack
t_body_material() {
${CXX:-g++} -std=c++20 -O1 -g -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" "$here/body_material_test.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/body_material_test"
ASAN_OPTIONS=detect_leaks=0 "$out/body_material_test"
}
par body_material t_body_material
t_bootpack_native() {
# per-mod native boot rollback (16f): the real publisher with failure injection and isolated owners
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/bootpack_native_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/bootpack_native_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bootpack_native_test" "$out"
}
par bootpack_native t_bootpack_native
t_bootpack_memory() {
# The real compiler over synthetic knowledge maps: bounded per-pack resources and compact rollback records.
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/bootpack_memory_test.cpp" "$here/../bootpack.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/bootpack_memory_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bootpack_memory_test"
}
par bootpack_memory t_bootpack_memory
t_bootpack_compile() {
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/bootpack_compile_test.cpp" "$here/../bootpack.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/bootpack_compile_test"
ASAN_OPTIONS=detect_leaks=0 "$out/bootpack_compile_test"
}
par bootpack_compile t_bootpack_compile
t_auto_knowledge() {
# The mods' recipes' knowledge (0.2.0-dev.32.3, the crafting menu's "new" mark): the one-pass build and the per-mod build's last layer
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/auto_knowledge_test.cpp" "$here/../bootpack.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/auto_knowledge_test"
ASAN_OPTIONS=detect_leaks=0 "$out/auto_knowledge_test"
}
par auto_knowledge t_auto_knowledge
t_body_runtime() {
# authored roster bodies (16f S3): the real compiler/publisher over a synthetic Fisher, and the local cook cache's admission
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -fsanitize=address,undefined \
  -I"$here/.." -I"$here/../../../third_party" \
  "$here/body_runtime_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../questpack.cpp" "$here/../bodypack.cpp" "$here/../motionclose.cpp" "$here/../motionpack.cpp" "$here/../questbuild.cpp" -o "$out/body_runtime_test"
ASAN_OPTIONS=detect_leaks=0 "$out/body_runtime_test"
}
par body_runtime t_body_runtime
t_body_native() {
${CXX:-g++} -std=c++20 -O1 -g -pthread -Wall -Wextra -Wno-missing-field-initializers -Wno-unused-function -fsanitize=address,undefined \
  -I"$here/host" -I"$here/.." -I"$here/../../../core/abi" -I"$here/../../../third_party" \
  "$here/body_native_test.cpp" "$here/../bootpack.cpp" "$here/../bodyadmit.cpp" "$here/../bodypack.cpp" "$here/../questbuild.cpp" -o "$out/body_native_test"
ASAN_OPTIONS=detect_leaks=0 "$out/body_native_test" "$out"
}
par body_native t_body_native
par_wait
