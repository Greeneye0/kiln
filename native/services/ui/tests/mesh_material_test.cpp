// SPDX-License-Identifier: MIT
#include "../mesh_material.h"
#include <cassert>
#include <cstdio>
#include <fstream>
using namespace kui::mesh;
int main(int argc, char** argv) {
    Source s{};
    s.depth=s.ground=true;
    auto light=cook::make(s,1);
    assert(light && cook::linked(*light));
    s.ground=false;
    s.vertex={1,3,2,4};
    s.fragment={16,19,21,22};
    auto p=cook::make(s,2);
    assert(p && cook::linked(*p) && p->vertex!=light->vertex);
    s.depth=false;
    assert(!cook::make(s,3)); // missing depth
    s.fragment[3]=23;
    auto flat=cook::make(s,3);
    assert(flat && cook::linked(*flat));
    s.vertex[0]=16; assert(!cook::make(s,4));
    s.vertex[0]=2; s.fragment[0]=4; assert(!cook::make(s,4));
    s.fragment[0]=~0u; assert(!cook::make(s,4));
    auto bad=*p;
    bad.fragment=flat->fragment;
    assert(!cook::linked(bad)); // wrong descriptor layout
    auto mutate=[&](uint32_t op,unsigned operand,uint32_t value){
        bad=*p;
        auto& w=bad.fragment;
        for (size_t i=5;i<w.size();i+=w[i]>>16) if ((w[i]&65535)==op) {
            assert(operand<(w[i]>>16));
            w[i+operand]=value;
            assert(!cook::linked(bad));
            return;
        }
        assert(false);
    };
    mutate(59,3,12); // StorageBuffer
    mutate(17,1,11); // Int64
    mutate(15,1,0);  // vertex entry point on the fragment
    mutate(50,3,99); // unapproved expression
    bad=*p; bad.fragment.pop_back(); assert(!cook::linked(bad));
    bad=*p; bad.source.vertex={}; assert(!cook::linked(bad));
    if (argc==2) {
        int n=0;
        for (const auto& program:{light,p,flat}) for (const auto* stage:{&program->vertex,&program->fragment}) {
            std::ofstream file(std::string(argv[1])+"/mesh-"+std::to_string(n++)+".spv",std::ios::binary);
            file.write(reinterpret_cast<const char*>(stage->data()),stage->size()*sizeof(uint32_t));
            file.close();
            assert(file.good());
        }
    }
    std::puts("mesh material: ground, two programs, bad types, resources, capability, storage, linkage and damaged modules passed");
}
