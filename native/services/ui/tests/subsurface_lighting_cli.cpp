// SPDX-License-Identifier: MIT
// g++ -std=c++20 -O2 subsurface_lighting.cpp tests/subsurface_lighting_cli.cpp -o patch
// patch [--no-neighbours|--unmarked] INPUT.spv OUTPUT.spv
#include "../subsurface_lighting.h"
#include <cstdio>
#include <fstream>
#include <iostream>
#include <string>
#include <string_view>

namespace kui::subsurface {
Verdict lighting_probe(const uint32_t*, size_t, std::vector<uint32_t>*, Info*, bool);
}

int main(int argc, char** argv) {
    using namespace kui::subsurface;
    // Scan all modules in one process. Never write any of the inputs.
    if (argc == 2 && std::string_view(argv[1]) == "--candidates") {
        for (std::string path; std::getline(std::cin, path);) {
            std::ifstream file(path, std::ios::binary | std::ios::ate);
            auto len = file.tellg();
            if (len < 0 || len % 4) return 2;
            std::vector<uint32_t> input(size_t(len) / 4);
            if (!file.seekg(0).read(reinterpret_cast<char*>(input.data()), len)) return 2;
            if (lighting_candidate(input.data(), input.size())) std::cout << path << '\n';
        }
        return 0;
    }
    std::string_view mode = argc == 4 ? argv[1] : "";
    if (argc != 3 && (argc != 4 || (mode != "--no-neighbours" && mode != "--unmarked"))) {
        std::fprintf(stderr, "usage: patch [--no-neighbours|--unmarked] INPUT.spv OUTPUT.spv\n");
        return 2;
    }
    std::ifstream file(argv[argc - 2], std::ios::binary | std::ios::ate);
    auto len = file.tellg();
    if (len < 0 || len % 4 || len > (1 << 22)) return 2;
    std::vector<uint32_t> input(size_t(len) / 4), output;
    if (!file.seekg(0).read(reinterpret_cast<char*>(input.data()), len)) return 2;
    Info info;
    auto result = mode.empty() ? patch_lighting(input.data(), input.size(), &output, &info)
                               : lighting_probe(input.data(), input.size(), &output, &info, mode == "--unmarked");
    if (result != Verdict::patched) {
        std::fprintf(stderr, "%s: %s\n", argv[argc - 2], info.why);
        return 1;
    }
    std::ofstream out(argv[argc - 1], std::ios::binary);
    out.write(reinterpret_cast<const char*>(output.data()), std::streamsize(output.size() * 4));
    out.close();
    if (!out) return 2;
    std::printf("patched %s (%zu -> %zu words)\n", argv[argc - 2], input.size(), output.size());
}
