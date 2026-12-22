// SPDX-License-Identifier: MIT
// overlay_patch_game_test.py's and overlay_gpu_test.py's helper: runs the glow patch and the overlay linker over shader modules from files.
//   overlay_patch_cli <out dir> <list of .spv paths, one a line>
// prints a line per module the glow patch accepts: path \t linked-or-why \t glow-copy-linked-or-why
#include <cstdint>
#include <cstdio>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>

#include "mesh_glow_patch.h"
#include "overlay_patch.h"
#include "shaders/model_overlay_spv.h"

namespace {

std::vector<uint32_t> read(const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    const std::string bytes((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    std::vector<uint32_t> words(bytes.size() / 4);
    bytes.copy(reinterpret_cast<char*>(words.data()), words.size() * 4);
    return words;
}

std::string link(const std::vector<uint32_t>& code, const std::string& to) {
    std::vector<uint32_t> out;
    kui::overlay_patch::Info info;
    using kui::overlay_patch::kBlockSpv;
    if (kui::overlay_patch::link(code.data(), code.size(), kBlockSpv, std::size(kBlockSpv), &out, &info) !=
        kui::overlay_patch::Verdict::linked)
        return info.why;
    std::ofstream(to, std::ios::binary).write(reinterpret_cast<const char*>(out.data()), std::streamsize(out.size() * 4));
    return "linked";
}

}  // namespace

int main(int argc, char** argv) {
    if (argc != 3) return 2;
    std::ifstream list(argv[2]);
    for (std::string path; std::getline(list, path);) {
        const std::vector<uint32_t> code = read(path);
        std::vector<uint32_t> glow;
        if (kui::mesh_glow::patch(code.data(), code.size(), &glow, nullptr) != kui::mesh_glow::Verdict::patched) continue;
        const std::string name = std::string(argv[1]) + path.substr(path.find_last_of('/'));
        std::ofstream(name + ".glow.spv", std::ios::binary)  // the shipped glow alone: overlay_gpu_test.py compares against it
            .write(reinterpret_cast<const char*>(glow.data()), std::streamsize(glow.size() * 4));
        const std::string plain = link(code, name + ".linked.spv"), both = link(glow, name + ".glow_linked.spv");
        std::printf("%s\t%s\t%s\n", path.c_str(), plain.c_str(), both.c_str());
    }
    return 0;
}
