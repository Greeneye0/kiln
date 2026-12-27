// SPDX-License-Identifier: MIT
// An original, minimal compute module. One sampled image, a depth fetch,
// a pixel and two neighbour coordinates. No game shader data.
#pragma once
#include <cstdint>
#include <initializer_list>
#include <vector>

namespace fixture {
struct Brick {
    std::vector<uint32_t> code{0x07230203, 0x10300, 0, 96, 0};
    std::vector<size_t> operands;
    void op(uint32_t opcode, std::initializer_list<uint32_t> args) {
        code.push_back((uint32_t(args.size()+1) << 16) | opcode);
        code.insert(code.end(), args);
    }
    enum Flow { direct, material, bypass };
    explicit Brick(unsigned neighbours = 2, bool other_function = false, Flow flow = direct) {
        op(17, {1}); // Shader
        op(11, {79,0x4c534c47,0x6474732e,0x3035342e,0}); // GLSL.std.450
        op(14, {0,1});
        op(15, {5,1,0x6d5f7363,0x6e6961}); // GLCompute cs_main
        op(16, {1,17,1,1,1});
        op(71, {13,34,0});
        op(71, {13,33,0});
        op(19, {2}); op(33, {3,2}); op(20,{75});
        op(22, {4,32}); // float, float2, float3, float4
        op(23, {5,4,2}); op(23, {6,4,3}); op(23, {7,4,4});
        op(21, {8,32,1}); op(23, {9,8,2}); // int, int2
        op(25, {10,4,1,0,0,0,1,0}); // sampled 2D
        op(32, {11,0,10});
        op(43, {8,12,0}); op(59, {11,13,0});
        op(46, {9,14}); op(43, {4,15,0}); op(43, {4,16,0x3f800000});
        op(41,{75,82});
        op(54, {2,1,0,3}); op(248, {17});
        if (flow == bypass) {
            op(247,{81,0}); op(250,{82,80,81}); op(248,{80});
        }
        op(61, {10,18,13});
        op(95, {7,19,18,14,2,12}); // ImageFetch, Lod 0
        op(81, {4,20,19,0});
        if (other_function) {
            op(253, {}); op(56, {});
            op(54, {2,70,0,3}); op(248, {71});
        }
        op(80, {6,21,15,15,20}); // pixel
        if (flow != direct) { op(249,{81}); op(248,{81}); }
        op(80, {7,72,15,15,16,16});
        if (flow == direct) {
            op(79, {6,73,72,72,0,1,2}); // XYZ of the homogeneous W row
            op(81, {4,74,72,3});
            op(148,{4,76,73,21});
            op(129,{4,77,76,74});
            op(136,{4,78,16,77});
        }
        for (unsigned n = 0; n < neighbours; ++n) {
            const auto id = 24 + n*4;
            op(80, {5,id,n ? 15u : 16u,n ? 16u : 15u});
            op(81, {4,id+1,id,0}); op(81, {4,id+2,id,1});
            op(80, {6,id+3,id+1,id+2,15});
            operands.push_back(code.size()-1);
            const auto r = 36 + n*12;
            const bool split = flow != direct && !n;
            for (unsigned k : {0u,3u,5u,7u}) {
                const auto row = split && k ? 80+k : 73u;
                if (split) op(79,{6,row,72,72,0,1,2});
                op(148,{4,r+k,row,id+3});
                if (split) op(81,{4,row+1,72,3});
                op(129,{4,r+k+1,r+k,row+1});
                if (!k) op(136,{4,r+2,16,r+1});
            }
            op(80,{6,r+9,r+4,r+6,r+8});
            op(142,{6,r+10,r+9,r+2});
            op(12,{6,r+11,79,69,r+10}); // Normalize
        }
        while (code.size() < 7500) op(0, {}); // match the size range of a real compute pass
        op(253, {}); op(56, {});
    }
};
}
