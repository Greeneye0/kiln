#!/bin/bash
# SPDX-License-Identifier: MIT
# How fast is this machine at what Kiln's build mostly does? The same C++ file, compiled for Windows by the image's clang-cl:
#   core     compiles a minute, one alone (three in a row, the middle one counts)
#   machine  compiles a minute with all of $PIPE_CORES busy (a fixed number of them, so that classes can be compared)
#   cpu_s    CPU seconds of one compile while all are busy
# About half a minute on 16 cores. Compiler, headers and source are fixed by the image and this file; a new image makes new
# figures. What else runs on the machine counts too: a class's figure is its best one. A forecast for another class multiplies
# CPU seconds by the ratio of the two cpu_s, and the length of a full machine by the ratio of the two machine figures.
# bench.sh [N]: N compiles in the second half instead of 72.
set -euo pipefail
units=${1:-72} cores=${PIPE_CORES:-$(nproc)} x=$XWIN_ROOT
cat >"$TMPDIR/bench.cpp" <<'EOF'
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <format>
#include <functional>
#include <map>
#include <regex>
#include <string>
#include <unordered_map>
#include <variant>
#include <vector>
template <int N> struct Work {
    std::map<std::string, std::vector<std::variant<int, std::string>>> m;
    std::string run(const std::string& s) {
        std::regex r("([a-z]+)([0-9]*)");
        std::smatch k;
        if (std::regex_match(s, k, r)) m[k[1]].emplace_back(N);
        std::vector<std::string> v;
        for (auto& [a, b] : m) v.push_back(std::format("{}:{}:{}", a, b.size(), N));
        std::ranges::sort(v, std::greater{});
        return v.empty() ? Work<N - 1>{}.run(s) : v.front();
    }
};
template <> struct Work<0> { std::string run(const std::string& s) { return s; } };
std::string bench(const std::string& s) { return Work<2>{}.run(s) + std::to_string(GetTickCount64() + UNIT); }
EOF
compile() {
  clang-cl --target=x86_64-pc-windows-msvc /nologo /c /O2 /EHsc /std:c++20 "/DUNIT=$1" /imsvc "$x/crt/include" /imsvc "$x/sdk/include/ucrt" \
    /imsvc "$x/sdk/include/um" /imsvc "$x/sdk/include/shared" "/Fo$TMPDIR/$1.obj" "$TMPDIR/bench.cpp"
  rm "$TMPDIR/$1.obj"
}
export -f compile; export x
now() { echo "${EPOCHREALTIME/./}"; }
compile 0  # the first one reads the files from the disk
one=()
for i in 1 2 3; do t=$(now); compile $i; one+=($(($(now) - t))); done
one=$(printf '%s\n' "${one[@]}" | sort -n | sed -n 2p)
busy() { awk 'NR == 2 {for (i = 1; i < 3; i++) {split($i, a, "[ms]"); s += a[1] * 60 + a[2]} print int(s * 1000)}' "$1"; }
times >"$TMPDIR/before"  # not through a pipe: that would be another process's time
t=$(now)
seq 100 $((99 + units)) | xargs -P "$cores" -I{} bash -c 'compile {}'
all=$(($(now) - t))
times >"$TMPDIR/after"
cpu=$((($(busy "$TMPDIR/after") - $(busy "$TMPDIR/before")) / units))
printf -v cpu '%d.%03d' $((cpu / 1000)) $((cpu % 1000))
core=$((600000000 / one)) machine=$((units * 600000000 / all))
printf -v core '%d.%d' $((core / 10)) $((core % 10)); printf -v machine '%d.%d' $((machine / 10)) $((machine % 10))
echo "bench: core $core, machine $machine compiles a minute, $cpu CPU seconds each ($cores cores, one alone $((one / 1000)) ms, $units together $((all / 1000)) ms)"
printf '{"facts": {"bench": {"core": %s, "machine": %s, "cpu_s": %s, "cores": %d, "units": %d}}}\n' "$core" "$machine" "$cpu" "$cores" "$units" >"$PIPE_REPORT"
