// SPDX-License-Identifier: MIT
#include "../restore_policy.h"
#include <chrono>
#include <cstdio>

int main() {
    int failures = 0;
    const auto check = [&](bool ok, const char* what) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", what); failures += !ok; };
    namespace fs = std::filesystem;
    const std::string sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    const fs::path rel = fs::path("blobs") / "ba" / (sha + ".json");
    const auto local = fs::temp_directory_path() / ("kiln-restore-test-" + std::to_string(
        std::chrono::steady_clock::now().time_since_epoch().count()));
    check(!ksaves::restore_keeps(rel, local, sha), "missing");
    std::ofstream(local, std::ios::binary) << "abx";
    check(!ksaves::restore_keeps(rel, local, sha), "same size, corrupt");
    std::ofstream(local, std::ios::binary) << "abc";
    check(ksaves::restore_keeps(rel, local, sha), "verified contents");
    check(!ksaves::restore_keeps("manifests/0000000001.pending.json", local, sha), "replace manifests");
    fs::remove(local);
    return failures ? 1 : 0;
}
