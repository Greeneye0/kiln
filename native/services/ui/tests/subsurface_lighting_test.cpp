// SPDX-License-Identifier: MIT
#include "../subsurface_lighting.h"
#include "../spirv_graft.h"
#include <cassert>
#include <cstdio>
#include <fstream>
#include <random>

using namespace kui::subsurface;
using namespace kui::spirv::graft;
using namespace kui::spirv::op_use;

static bool refused(const Words& w) {
    Words out = {11,22};
    Info info;
    auto result = patch_lighting(w.data(),w.size(),&out,&info);
    assert(info.verdict == result);
    if (result == Verdict::patched) return false;
    assert((out == Words{11,22}) && *info.why);
    return true;
}

int main(int argc,char** argv) {
    assert(argc == 3);
    std::ifstream file(argv[1],std::ios::binary|std::ios::ate);
    auto len = file.tellg();
    assert(len > 0 && len % 4 == 0);
    Words w(size_t(len)/4), out;
    assert(file.seekg(0).read(reinterpret_cast<char*>(w.data()),len));
    assert(lighting_candidate(w.data(),w.size()));
    Info info;
    if (patch_lighting(w.data(),w.size(),&out,&info) != Verdict::patched) {
        std::fprintf(stderr,"refused fixture: %s\n",info.why);
        return 1;
    }
    std::ofstream(argv[2],std::ios::binary).write(reinterpret_cast<const char*>(out.data()),out.size()*4);
    Module game, linked;
    assert(game.parse(w.data(),w.size()) && linked.parse(out.data(),out.size()));
    assert(!lighting_candidate(nullptr,10));
    assert(refused({}));
    assert(refused(out));
    for (size_t n=0; n<w.size(); ++n) {
        Words truncated(w.begin(),w.begin()+n);
        assert(refused(truncated));
    }
    std::printf("%zu truncations refused\n",w.size());
    unsigned failures = 0, cases = 0;
    auto expect = [&](Inst x,uint32_t k,Id v,const char* what) {
        Words mutated = w;
        assert(k < x.wc);
        mutated[x.w-w.data()+k] = v;
        if (!refused(mutated)) {
            std::fprintf(stderr,"accepted %s\n",what);
            ++failures;
        }
        ++cases;
    };
    for (auto x : game.code) {
        if (x.op == OpPhi && game[x[3]].op == FAdd) {
            expect(x,4,x[6],"duplicate phi predecessor");
            expect(x,3,x[5],"incoming value from the other arm");
        }
        if (x.op == OpImageFetch) {
            expect(x,3,w[3],"undefined texture");
            expect(x,5,0,"not an explicit LOD read");
        }
        if (x.op == MemberDecorate && x[4] == 176) expect(x,4,180,"moved matrix");
        if (x.op == FLessEqual) expect(x,4,x[3],"different point cutoff");
        if (x.op == OpBranchConditional) {
            expect(x,1,w[3],"undefined condition");
            if (game[x[1]].op == FLessEqual)
                expect(x,1,game.one(154,[](Inst){return true;}),"unrelated cull branch");
        }
        if (x.op == OpImageFetch && game[game[x[4]].type()][2] == game.type(TypeInt,32)) {
            auto coords = game.one(124,[](Inst){return true;}); // OpBitcast, signed coordinate
            if (game[coords].block == x.block) expect(x,4,coords,"shifted or signed depth coordinates");
        }
        if (x.op == MemberDecorate && x[1] != 0 && x[2] == 3 && x[4] == 48)
            expect(x,4,64,"moved fourth matrix row");
        if (x.op == OpVectorShuffle && game[x[3]].op == OpCompositeExtract)
            expect(x,5,2,"wrong projection row swizzle");
        if (x.op == OpCompositeExtract && game[x[3]].op == CopyLogical && x[4] == 0 && game[x.type()].op == TypeVector)
            expect(x,4,2,"wrong light direction or matrix row");
        if (x.op == OpImageFetch) expect(x,4,game.literal(game.type(TypeInt,32),0),"scalar texture coordinate");
        if (x.op == OpExtInst && x[4] == 80) expect(x,1,game.type(TypeInt,32),"wrong NMax type");
        if (x.op == OpLoad && game[x.type()].op == TypeImage) expect(x,1,game.type(TypeInt,32),"non-image descriptor");
    }
    std::printf("%u shape and SSA cases, %u failures\n",cases,failures);
    if (failures) return 1;

    std::mt19937 gen(0);
    unsigned rejected=0;
    for (unsigned i=0; i<2048; ++i) {
        Words changed = w;
        auto& word = changed[gen()%changed.size()];
        word = i%3 ? word ^ (1u << (gen()%32)) : gen();
        rejected += refused(changed);
    }
    std::printf("2048 random word mutations, %u refused\n",rejected);
}
