// SPDX-License-Identifier: MIT
// Player -> crafter, during the villager graph merge. Same segmented JointAnimation
// format as tools/kfc/kfc/anim.py. No game pointer survives the resource read.
#pragma once
#include "blob.h"
#include <algorithm>
#include <bit>
#include <cmath>
#include <cstring>
#include <span>
#include <source_location>
#include <stdexcept>
#include <unordered_map>

namespace kpa::retarget {
using View = std::span<const uint8_t>;
inline void require(bool ok, std::source_location where = std::source_location::current()) {
    if (!ok) throw std::runtime_error("unexpected skeleton, clip or mask layout at crafter_clip.h line " + std::to_string(where.line()));
}
template<class T> T get(View v, size_t pos) {
    require(pos <= v.size() && sizeof(T) <= v.size() - pos);
    T x;
    std::memcpy(&x, v.data() + pos, sizeof x);
    return x;
}
template<class T> void put(Bytes& v, size_t pos, T x) {
    require(pos <= v.size() && sizeof(T) <= v.size() - pos);
    std::memcpy(v.data() + pos, &x, sizeof x);
}
template<class T> void append(Bytes& v, T x) {
    size_t n = v.size();
    v.resize(n + sizeof x);
    put(v, n, x);
}
inline View array(View b, size_t at, size_t stride) {
    const auto rel = get<int32_t>(b, at);
    const auto count = get<uint32_t>(b, at + 4);
    require(rel > 0 && at + rel <= b.size() && count <= (b.size() - at - rel) / stride);
    return b.subspan(at + rel, count * stride);
}
struct Q {
    float x, y, z, w;
    Q inverse() const { return {-x,-y,-z,w}; }
    Q operator*(Q b) const {
        return {w*b.x + x*b.w + y*b.z - z*b.y, w*b.y - x*b.z + y*b.w + z*b.x,
                w*b.z + x*b.y - y*b.x + z*b.w, w*b.w - x*b.x - y*b.y - z*b.z};
    }
    Q operator*(float k) const { return {x*k,y*k,z*k,w*k}; }
    Q operator+(Q b) const { return {x+b.x,y+b.y,z+b.z,w+b.w}; }
    Q rotate(Q p) const { return *this * p * inverse(); }
    float length() const { return std::sqrt(x*x+y*y+z*z+w*w); }
};

// These resources come from the installed game. Locate top-level fields in the
// running image and verify the packed segment, joint and mask formats the codec
// understands before reading a single track. No addresses are kept after cook.
struct Format {
    size_t joint_count, names, parents, pose, orientation, position;
    size_t root, hash, pf, pt, headers, data, fps, frames, joints;
    explicit Format(const TypeDb& db) {
        const Type* type = nullptr;
        auto select = [&](const char* name) {
            type = db.get(name);
            require(type && type->kind == K_STRUCT);
            return type->size;
        };
        auto field = [&](const char* name, const char* expected, size_t width) {
            size_t at;
            const Type* t = member(db, type, name, &at);
            if (!t || t->name != expected || t->size != width)
                throw std::runtime_error("unsupported field " + type->name + "." + name);
            return at;
        };
        auto blob = [&](const char* name, const char* of, size_t width) {
            size_t at;
            const Type* t = member(db, type, name, &at);
            if (!t || t->kind != K_BLOB_ARRAY || t->size != 8 || !t->inner_t ||
                t->inner_t->name != of || t->inner_t->size != width)
                throw std::runtime_error("unsupported array " + type->name + "." + name);
            return at;
        };
        select("keen::ModelHierarchyResource");
        joint_count = field("jointCount","keen::uint32",4);
        names = blob("jointNames","keen::uint32",4);
        parents = blob("jointParentIndices","keen::uint16",2);
        pose = blob("defaultPoseJoints","keen::AnimationJoint",48);
        select("keen::AnimationJoint");
        orientation = field("orientation","keen::Quaternion",sizeof(Q));
        position = field("position","keen::Vector3",sizeof(Q));

        root = select("keen::JointAnimation");
        hash = field("hierarchyHash","keen::uint64",8);
        pf = field("positionFactor","keen::float32",4);
        pt = field("positionTangent","keen::float32",4);
        headers = blob("headers","keen::JointAnimationHeader",20);
        data = blob("data","keen::vf32_data",16);
        fps = field("fps","keen::uint16",2);
        frames = field("frameCount","keen::uint16",2);
        joints = field("jointCount","keen::uint16",2);
        require(root <= 4096 && root % 4 == 0 && type->count == 10);
        select("keen::JointAnimationHeader");
        require(field("dataOffset","keen::uint32",4) == 0);
        size_t at = 4;
        for (auto name : {"startTime","endTime","usedOrientationJoints","nonConstOrientationJoints",
                          "usedPositionJoints","nonConstPositionJoints","usedScaleJoints","nonConstScaleJoints"}) {
            require(field(name,"keen::uint16",2) == at);
            at += 2;
        }
        require(select("keen::anim_graph::BoneMaskResource") == 8);
        require(blob("entries","keen::anim_graph::BoneMaskEntryResource",8) == 0);
        select("keen::anim_graph::BoneMaskEntryResource");
        require(field("boneIndex","keen::uint8",1) == 0 && field("weight","keen::float32",4) == 4);
    }
};

struct Rig {
    uint64_t hash = 0xcbf29ce484222325ULL;
    uint16_t count;
    bool carpenter = false;
    std::vector<uint32_t> names;
    std::vector<uint16_t> parents;
    std::vector<Q> world, positions;
    Q parent(uint16_t j) const { return j ? world.at(parents.at(j)) : Q{0,0,0,1}; }
    Rig(const Format& f, View raw) {
        auto n = get<uint32_t>(raw, f.joint_count);
        auto names_blob = array(raw, f.names, 4), parent_blob = array(raw, f.parents, 2), pose = array(raw, f.pose, 48);
        // The built-in combat graph stacks six poses. The game gives each
        // creature 128 KiB, with no bounds check (anicook/posestack.py).
        require(n >= 2 && n <= UINT8_MAX + 1u && 6 * (48 * ((n+3) & ~3u) + 16) <= 131072);
        require(names_blob.size() == n*4 && parent_blob.size() >= n*2 && pose.size() >= n*48);
        count = static_cast<uint16_t>(n);
        for (uint8_t x : names_blob) hash = (hash ^ x) * 0x100000001b3ULL;
        carpenter = hash == 0xfb11aa5dd3b8b738ULL && count == 108;
        for (uint16_t i = 0; i < n; ++i) {
            names.push_back(get<uint32_t>(names_blob, 4*i));
            parents.push_back(get<uint16_t>(parent_blob, 2*i));
            require(!i || parents.back() < i);
            Q q = get<Q>(pose, 48*i+f.orientation), p = get<Q>(pose, 48*i+f.position);
            p.w = 0;
            require(std::abs(q.length()-1) < .01f && p.length() < 100);
            // The carpenter's bind root points down. His own upright idle
            // (8261a277) uses a half turn about Y and hips above the origin.
            if (carpenter && !i) q = {0,-1,0,0};
            if (carpenter && i == 1) {
                q = {-.70710678f,-.70710678f,0,0};
                p = {p.x,p.z,-p.y,0};
            }
            Q global = parent(i) * q;
            world.push_back(global * (1 / global.length()));
            positions.push_back(p);
        }
    }
};

// Preserve the motion relative to the bind pose in model space. Left/right
// multiplication is linear, so the exact same transform applies to Hermite tangents.
struct Mapping {
    const Rig& src;
    const Rig& dst;
    std::vector<int> to, from;
    std::vector<Q> left, right;
    float ratio;
    Mapping(const Rig& a, const Rig& b) : src(a), dst(b), to(a.count, -1), from(b.count, -1), left(a.count), right(a.count) {
        require(a.hash == 0xfc3f3c1de4e88993ULL && a.count == 102);
        auto bind = [&](int i, int j) {
            require(from.at(j) == -1 && to.at(i) == -1);
            to[i] = j;
            from[j] = i;
            left[i] = b.parent(j).inverse() * a.parent(i);
            right[i] = a.world[i].inverse() * b.world[j];
        };
        if (b.carpenter) {
            // The carpenter uses different names, extra leg joints and a rotated root.
            for (int i = 0; i < 6; ++i) bind(i,i);
            for (int i = 6; i <= 9; ++i) bind(i,i+1);
            for (int i = 10; i <= 17; ++i) bind(i,i+2);
            for (int i = 39; i <= 44; ++i) bind(i,i+16);
            for (int i = 69; i <= 74; ++i) bind(i,i-2);
        } else {
            std::unordered_map<uint32_t,int> lookup;
            for (int j = 0; j < b.count; ++j) require(lookup.emplace(b.names[j], j).second);
            for (int i = 0; i < a.count; ++i)
                if (auto it = lookup.find(a.names[i]); it != lookup.end()) bind(i,it->second);
        }
        for (int i : {0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,39,40,41,42,43,44,69,70,71,72,73,74}) require(to[i] >= 0);
        require(to[0] == 0 && to[1] == 1);
        ratio = b.positions[1].length() / a.positions[1].length();
        require(ratio > .2f && ratio < 3);
    }
    Bytes mask(View input) const {
        View entries = array(input, 0, 8);
        require(entries.size() == src.count * 8u);
        Bytes out(8 + 8*dst.count);
        put(out, 0, 8u);
        put(out, 4, uint32_t(dst.count));
        for (unsigned j = 0; j < dst.count; ++j) {
            auto x = j;
            while (from[x] < 0) x = dst.parents[x];
            const unsigned i = from[x];
            require(get<uint8_t>(entries, i*8) == i);
            const float w = get<float>(entries, i*8+4);
            require(w >= 0 && w <= 1);
            put(out, 8+j*8, uint8_t(j));
            put(out, 12+j*8, w);
        }
        return out;
    }

    Bytes clip(const Format& f, View bytes) const {
        require(bytes.size() >= f.root);
        require(get<uint64_t>(bytes,f.hash) == src.hash && get<uint16_t>(bytes,f.joints) == src.count);
        const float pf = get<float>(bytes,f.pf), pt = get<float>(bytes,f.pt);
        const auto frames = get<uint16_t>(bytes,f.frames);
        require(frames && get<uint16_t>(bytes,f.fps) && pf >= 0 && pt >= 0 && std::isfinite(pf+pt));
        auto headers = array(bytes,f.headers,20), data = array(bytes,f.data,16);
        const size_t start = (f.root + headers.size() + 15) & ~size_t(15);
        require(!headers.empty() && headers.size() <= size_t(frames)*20);
        Bytes out(start);
        std::copy_n(bytes.begin(), f.root, out.begin());
        std::copy(headers.begin(), headers.end(), out.begin()+f.root);
        // Root and hips move in their parent's coordinates. Leave the limbs, clothes
        // and accessories at the crafter's own lengths. Allow for mixing three axes.
        Q offset = dst.positions[1] + left[1].rotate(src.positions[1]) * (-ratio);
        float op = std::max(pf*ratio*1.74f + offset.length()/32767.f, 1e-9f);
        if (dst.carpenter) op = std::max(op, dst.positions[1].length()/32767.f);
        float ot = std::max(pt*ratio*1.74f, 1e-9f);
        require(std::isfinite(op+ot));
        put(out,f.hash,dst.hash);
        put(out,f.pf,op);
        put(out,f.pt,ot);
        put(out,f.headers,uint32_t(f.root-f.headers));
        put(out,f.data,uint32_t(start-f.data));
        put(out,f.joints,dst.count);
        uint16_t end = 0;
        for (size_t i = 0; i < headers.size(); i += 20) {
            size_t p = get<uint32_t>(headers,i);
            const auto begin = get<uint16_t>(headers,i+4);
            require(begin == end);
            end = get<uint16_t>(headers,i+6);
            // Segment endpoints describe the full mask window. The last one
            // usually extends past frameCount (anim.encode writes start+63).
            require(begin < frames && end > begin && end-begin <= 63);
            put(out,f.root+i,uint32_t(out.size()-start));
            for (int ch = 0; ch < 3; ++ch) {
                const size_t at = i+8+4*ch;
                auto used = get<uint16_t>(headers,at), animated = get<uint16_t>(headers,at+2);
                require(animated <= used && used <= src.count);
                size_t masks = p;
                p += size_t(animated)*8;
                std::vector<bool> seen(src.count), taken(dst.count);
                Bytes tracks;
                uint16_t active = 0, kept = 0;
                auto joint = [&]() {
                    auto id = get<uint16_t>(data,p);
                    p += 2;
                    require(id < src.count && !seen[id]);
                    seen[id] = true;
                    return id;
                };
                auto pack = [&](float x) {
                    require(std::isfinite(x));
                    append(tracks, int16_t(std::round(std::clamp(x,-32767.f,32767.f))));
                };
                auto component = [&]() -> float {
                    auto value = get<int16_t>(data,p);
                    p += 2;
                    return value;
                };
                for (unsigned k = 0; k < used; ++k) {
                    const auto id = joint();
                    const uint64_t bits = k < animated ? get<uint64_t>(data,masks+8*k) : 0;
                    require(k >= animated || (std::popcount(bits) >= 2 && (bits & 1)));
                    const int count = k < animated ? std::popcount(bits)*2 : 1;
                    if (to[id] < 0 || ch == 2 || (ch == 1 && id > 1)) {
                        p += size_t(count) * (ch == 0 ? 8 : 6);
                        continue;
                    }
                    if (bits) {
                        append(out,bits);
                        ++active;
                    }
                    taken[to[id]] = true;
                    ++kept;
                    append(tracks,uint16_t(to[id]));
                    for (int l = 0; l < count; ++l) {
                        Q q{component(),component(),component(),0};
                        if (!ch) {
                            q.w = component();
                            q = left[id] * q * right[id];
                            if (!(l & 1)) require(q.length() > 32000 && q.length() < 33500);
                        } else {
                            const bool tangent = l & 1;
                            q = left[id].rotate(q) * ((tangent ? pt : pf) * ratio);
                            if (!tangent && id == 1) q = q + offset;
                            q = q * (1 / (tangent ? ot : op));
                        }
                        pack(q.x); pack(q.y); pack(q.z);
                        if (!ch) pack(q.w);
                    }
                }
                // A player clip may use its default root and hips. On the carpenter
                // the defaults in the hierarchy would put his feet above his head.
                if (dst.carpenter && ch != 2) {
                    for (uint16_t j = ch == 0 ? 0 : 1; j < 2; ++j) {
                        if (taken[j]) continue;
                        taken[j] = true;
                        ++kept;
                        append(tracks, j);
                        Q q = ch ? dst.positions[j] * (1/op) : (dst.parent(j).inverse() * dst.world[j]) * 32767.f;
                        pack(q.x); pack(q.y); pack(q.z);
                        if (!ch) pack(q.w);
                    }
                }
                auto defaults = get<uint16_t>(data,p);
                p += 2;
                require(defaults + used == src.count);
                while (defaults--) joint();
                p = (p+7) & ~size_t(7);
                put(out,f.root+at,kept);
                put(out,f.root+at+2,active);
                out.insert(out.end(),tracks.begin(),tracks.end());
                append(out,uint16_t(dst.count-kept));
                for (uint16_t j = 0; j < dst.count; ++j)
                    if (!taken[j]) append(out,j);
                out.resize((out.size()+7) & ~size_t(7));
            }
            require(p <= data.size());
            if (i+20 < headers.size()) require(get<uint32_t>(headers,i+20) == p);
        }
        require(end+1 >= frames);
        out.resize((out.size()+31) & ~size_t(15));  // final unaligned SIMD read
        put(out,f.data+4,uint32_t((out.size()-start)/16));
        return out;
    }
};
}  // namespace kpa::retarget
