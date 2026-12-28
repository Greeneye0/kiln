// SPDX-License-Identifier: MIT
// The figure's swinging lines (figure_lines_core.h) against the game's pool rebuilt from its code (client 27410447):
// the constructor 0x12112f0, add 0x1211810, remove 0x1212c70 and the six functions that take a place, each deciding by
// the very byte Kiln changes. The blocks and the list of free places have guard bytes on both sides; an address past
// those is counted, where the game would crash or change someone else's memory.
#undef NDEBUG
#include <algorithm>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <numeric>
#include <random>
#include <vector>

#include "figure_lines_core.h"

namespace {

using namespace kfl;

constexpr uint32_t kBlock = 0x5100, kLines = 32, kNone = 0xffff;
constexpr size_t kGuard = 0x6000;  // more than a block
constexpr uint8_t kGuardByte = 0xa5;

// ---- the game's code bytes ----
struct FakeCode final : Code {
    std::map<uintptr_t, uint8_t> mem, file;
    std::map<KilnHandle, std::pair<uintptr_t, uint8_t>> patches;
    KilnHandle next = 1;
    bool has_file = true;
    int refuse_patch_at = -1, patched = 0;  // the n-th patch fails

    bool live(uintptr_t at, uint8_t* out, size_t n) override { return copy(mem, at, out, n); }
    bool original(uintptr_t at, uint8_t* out, size_t n) override { return has_file && copy(file, at, out, n); }
    bool patch(uintptr_t at, uint8_t value, KilnHandle* out) override {
        if (patched++ == refuse_patch_at) return false;
        patches[next] = {at, mem.at(at)};
        mem.at(at) = value;
        *out = next++;
        return true;
    }
    bool unpatch(KilnHandle h) override {
        const auto it = patches.find(h);
        if (it == patches.end()) return false;
        mem.at(it->second.first) = it->second.second;
        patches.erase(it);
        return true;
    }
    static bool copy(const std::map<uintptr_t, uint8_t>& from, uintptr_t at, uint8_t* out, size_t n) {
        for (size_t i = 0; i < n; ++i) {
            const auto it = from.find(at + i);
            if (it == from.end()) return false;
            out[i] = it->second;
        }
        return true;
    }
};

enum Fn { Remove, Colliders, Gravity, Air, Move, Place, Read };

struct Program {
    FakeCode code;
    std::array<Site, 7> guards = kGuards;
    Site room = kRoom;
    Program() {
        uintptr_t at = 0x1000;
        for (Site& s : guards) lay(s, at += 0x100);
        lay(room, at += 0x100);
        code.file = code.mem;
    }
    void lay(Site& s, uintptr_t at) {
        s.at = at;
        for (size_t i = 1; i <= s.lead; ++i) code.mem[at - i] = static_cast<uint8_t>(0x10 + i);
        code.mem[at] = s.from;
    }
    // Whether the function leaves `place` alone: the jump after `cmp place, 0xffff`, as its opcode says.
    bool leaves(Fn fn, uint32_t place) const {
        switch (code.mem.at(guards[fn].at)) {
            case 0x74: case 0x84: return place == kNone;  // je past the end
            case 0x73: case 0x83: return place >= kNone;  // jae past the end
            case 0x75: return place == kNone;             // jne to the work
            case 0x72: return place >= kNone;             // jb to the work
        }
        assert(!"another opcode");
        return true;
    }
    uint32_t blocks() const { return code.mem.at(room.at); }
};

// ---- the pool ----
struct Memory {
    std::vector<uint8_t> bytes;
    size_t size;
    explicit Memory(size_t n) : bytes(n + 2 * kGuard, kGuardByte), size(n) { std::memset(bytes.data() + kGuard, 0, n); }
    uint8_t* begin() { return bytes.data() + kGuard; }
    bool whole() const {
        const auto ok = [](uint8_t b) { return b == kGuardByte; };
        return std::all_of(bytes.begin(), bytes.begin() + kGuard, ok) && std::all_of(bytes.end() - kGuard, bytes.end(), ok);
    }
};

struct PoolHead {  // the fields left_out reads, where the game has them
    uint8_t pad[0x28];
    uint64_t free, room;
};
struct SceneHead {
    PoolHead* pool = nullptr;
    void* queue = nullptr;
};

struct Pool {
    const Program& p;
    Memory blocks, list;
    PoolHead head{};
    int wild = 0, grow = 0;  // writes past even the guards; places pushed on a full list
    explicit Pool(const Program& program)
        : p(program), blocks(size_t{program.blocks()} * kBlock), list(size_t{program.blocks()} * kLines * 2) {
        head.room = p.blocks() * uint64_t{kLines};
        while (head.free < head.room) {
            const auto v = static_cast<uint16_t>(head.room - 1 - head.free);
            std::memcpy(list.begin() + 2 * head.free++, &v, 2);
        }
    }
    void write(uint32_t place, uint32_t field, uint32_t value) {
        const int64_t at = static_cast<int64_t>(uint64_t{place >> 5} * kBlock) + (place & 31) * 4 + field;
        if (at + 4 > static_cast<int64_t>(blocks.size + kGuard)) return void(++wild);
        std::memcpy(blocks.begin() + at, &value, 4);
    }
    uint32_t add() {
        if (!head.free) return kNone;
        uint16_t place = 0;
        std::memcpy(&place, list.begin() + 2 * --head.free, 2);
        write(place, 0x480, 1);
        return place;
    }
    void remove(uint32_t place) {
        if (p.leaves(Remove, place)) return;
        if (head.free + 1 > head.room) return void(++grow);  // no function to grow with: the game stops here
        const auto v = static_cast<uint16_t>(place);
        std::memcpy(list.begin() + 2 * head.free++, &v, 2);
        for (uint32_t field = 0; field < kBlock; field += 0x80) write(place, field, 0);
    }
    void frame(uint32_t place) {  // what the scene does with each line each frame, and when the figure jumps
        if (!p.leaves(Colliders, place)) for (uint32_t i = 0; i < 4; ++i) write(place, 0x4900 + i * 0x80, 7);
        if (!p.leaves(Gravity, place)) write(place, 0x3c80, 7);
        if (!p.leaves(Air, place)) write(place, 0x4200, 7);
        if (!p.leaves(Move, place)) write(place, 0x2800, 7);
        if (!p.leaves(Place, place)) write(place, 0x2280, 7);
        if (!p.leaves(Read, place)) {
            const uint64_t at = uint64_t{place >> 5} * kBlock;
            wild += at >= blocks.size;
        }
    }
    std::vector<uint16_t> places() {
        std::vector<uint16_t> out(head.free);
        if (!out.empty()) std::memcpy(out.data(), list.begin(), head.free * 2);
        std::sort(out.begin(), out.end());
        return out;
    }
    bool sound() {  // the free places are places, and none twice
        const auto all = places();
        return wild == 0 && grow == 0 && blocks.whole() && list.whole() && std::adjacent_find(all.begin(), all.end()) == all.end() &&
               (all.empty() || all.back() < head.room);
    }
};

// ---- a drawn model's records, as 0xe92b0 and 0xe99e0 keep them ----
struct Record {
    uint32_t id = 0;
    uint8_t pad[0x8c]{};
};
static_assert(sizeof(Record) == 0x90);
struct Model {
    Record* records = nullptr;
    uint64_t count = 0;
    std::vector<Record> own;
};
constexpr Offsets kOff = {offsetof(Model, records), offsetof(Model, count), sizeof(Record), offsetof(SceneHead, queue),
                          offsetof(SceneHead, pool), offsetof(PoolHead, free), offsetof(PoolHead, room)};

bool read(uintptr_t at, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(at), n);
    return true;
}

struct Figure {
    Pool pool;
    SceneHead scene;
    std::vector<std::unique_ptr<Model>> worn;
    explicit Figure(const Program& p) : pool(p) { scene.pool = &pool.head; }
    std::optional<LeftOut> wear(uint32_t lines) {
        auto m = std::make_unique<Model>();
        m->own.resize(lines);
        m->records = m->own.data();
        m->count = lines;
        for (Record& r : m->own) r.id = pool.add() + 1;  // a line without a place: 0x10000
        const auto out = left_out(&read, kOff, reinterpret_cast<uintptr_t>(&scene), reinterpret_cast<uintptr_t>(m.get()));
        worn.push_back(std::move(m));
        return out;
    }
    static uint32_t place(const Record& r) { return uint32_t{static_cast<uint16_t>(r.id)} - 1; }
    void frame() {
        for (const auto& m : worn)
            for (const Record& r : m->own) pool.frame(place(r));
    }
    void take_off(size_t i) {
        for (const Record& r : worn[i]->own) pool.remove(place(r));
        worn.erase(worn.begin() + static_cast<ptrdiff_t>(i));
    }
};

Program changed() {
    Program p;
    Patcher patcher;
    const Outcome o = patcher.apply(p.code, p.guards, p.room);
    assert(o.result == Result::Applied && o.why.empty() && patcher.changed() == 8 && p.blocks() == 8);
    return p;
}

void the_game_alone_writes_past_the_block() {
    Program p;
    Figure f(p);
    const auto out = f.wear(33);
    assert(out && out->lines == 1 && out->wanted == 33 && out->room == 32);
    f.frame();
    assert(f.pool.wild > 0);
    f.take_off(0);
    const auto free = f.pool.places();
    assert(!f.pool.sound() && (f.pool.grow || (!free.empty() && free.back() == kNone)));  // 0xffff is a free place now
    Figure g(p);
    g.wear(32);
    g.frame();
    g.take_off(0);
    assert(g.pool.sound());  // 32 are fine
}

void any_number_in_and_out(const Program& p, uint32_t room) {
    std::mt19937 rng(1);
    for (const uint32_t total : {1u, 31u, 32u, 33u, 40u, 255u, 256u, 257u, 300u, 1000u})
        for (int order = 0; order < 6; ++order) {
            Figure f(p);
            assert(f.pool.head.room == room);
            for (int again = 0; again < 2; ++again) {
                std::optional<LeftOut> said;
                for (uint32_t left = total; left;) {
                    const uint32_t n = std::min<uint32_t>(left, 1 + rng() % 9);
                    const auto out = f.wear(n);
                    left -= n;
                    assert(out.has_value() == (total - left > room));
                    if (out) assert(out->room == room && out->wanted == room + out->lines && out->lines <= n);
                    if (out && !said) said = out;
                    f.frame();
                    assert(f.pool.sound());
                }
                assert(said.has_value() == (total > room));
                assert(f.pool.head.free == (total < room ? room - total : 0));
                // some change places, in any order
                for (int i = 0; i < 30 && !f.worn.empty(); ++i) {
                    const size_t at = rng() % f.worn.size();
                    const auto n = static_cast<uint32_t>(f.worn[at]->count);
                    f.take_off(at);
                    f.wear(n);
                    f.frame();
                    assert(f.pool.sound());
                }
                while (!f.worn.empty()) {
                    f.take_off(order == 0 ? 0 : order == 1 ? f.worn.size() - 1 : rng() % f.worn.size());
                    f.frame();
                    assert(f.pool.sound());
                }
                std::vector<uint16_t> all(room);
                std::iota(all.begin(), all.end(), uint16_t{0});
                assert(f.pool.places() == all);  // every place is free again
            }
        }
}

void the_rules() {
    const auto same = [](const Program& p) { return p.code.mem == p.code.file && p.code.patches.empty(); };
    for (size_t i = 0; i < kGuards.size(); ++i) {  // each guard on its own stops all of it
        {
            Program p;  // another module's byte
            p.code.mem[p.guards[i].at] = 0xe9;
            const auto before = p.code.mem;
            Patcher patcher;
            const Outcome o = patcher.apply(p.code, p.guards, p.room);
            assert(o.result == Result::Conflict && o.why.find(p.guards[i].name) == 0 && p.code.mem == before && !patcher.changed());
        }
        {
            Program p;  // another module's change right before it
            p.code.mem[p.guards[i].at - 1] ^= 1;
            Patcher patcher;
            assert(patcher.apply(p.code, p.guards, p.room).result == Result::Conflict && !patcher.changed());
        }
        {
            Program p;  // another program: the file itself has another byte
            p.code.file[p.guards[i].at] = p.code.mem[p.guards[i].at] = 0x90;
            Patcher patcher;
            assert(patcher.apply(p.code, p.guards, p.room).result == Result::Refused && same(p));
        }
        {
            Program p;
            p.code.mem.erase(p.guards[i].at);
            Patcher patcher;
            assert(patcher.apply(p.code, p.guards, p.room).result == Result::Failed && p.code.patches.empty());
        }
        {
            Program p;  // the i-th cannot be written: the ones before it go back
            p.code.refuse_patch_at = static_cast<int>(i);
            Patcher patcher;
            assert(patcher.apply(p.code, p.guards, p.room).result == Result::Failed && same(p) && !patcher.changed());
        }
        {
            Program p;  // the same change by someone else stays theirs
            p.code.mem[p.guards[i].at] = p.guards[i].to;
            Patcher patcher;
            assert(patcher.apply(p.code, p.guards, p.room).result == Result::Applied && patcher.changed() == 7 && p.blocks() == 8);
        }
    }
    {
        Program p;  // another number of blocks than the game's: theirs, and guarded
        p.code.mem[p.room.at] = 4;
        Patcher patcher;
        const Outcome o = patcher.apply(p.code, p.guards, p.room);
        assert(o.result == Result::Guarded && o.others && !o.why.empty() && patcher.changed() == 7 && p.blocks() == 4);
        any_number_in_and_out(p, 128);
    }
    {
        Program p;  // no room, but guarded
        p.code.refuse_patch_at = 7;
        Patcher patcher;
        const Outcome o = patcher.apply(p.code, p.guards, p.room);
        assert(o.result == Result::Guarded && !o.others && p.blocks() == 1);
        any_number_in_and_out(p, 32);
    }
    {
        Program p;  // without a view of the exe file the live bytes decide
        p.code.has_file = false;
        Patcher patcher;
        assert(patcher.apply(p.code, p.guards, p.room).result == Result::Applied);
        assert(patcher.apply(p.code, p.guards, p.room).result == Result::Applied && patcher.changed() == 8);  // once
    }
}

void who_is_counted() {
    const Program p = changed();
    Figure f(p);
    for (int i = 0; i < 40; ++i) assert(!f.wear(6 + (i < 16)));  // 256
    const auto out = f.wear(5);
    assert(out && out->lines == 5 && out->wanted == 261 && out->room == 256);
    const auto scene = reinterpret_cast<uintptr_t>(&f.scene), model = reinterpret_cast<uintptr_t>(f.worn.back().get());
    int queue = 0;
    f.scene.queue = &queue;  // the world: its queue finds places by itself
    assert(!left_out(&read, kOff, scene, model));
    f.scene.queue = nullptr;
    assert(left_out(&read, kOff, scene, model));
    assert(!left_out(&read, kOff, 0, model) && !left_out(&read, kOff, scene, 0));
    int reads = 0;
    const auto count_only = [&](uintptr_t at, void* to, size_t n) { return ++reads, read(at, to, n); };
    assert(left_out(count_only, kOff, scene, model));
    for (int stop = 0, all = reads; stop < all; ++stop) {  // an address that cannot be read anywhere on the way
        int n = 0;
        assert(!left_out([&](uintptr_t at, void* to, size_t size) { return n++ != stop && read(at, to, size); }, kOff, scene, model));
    }
    f.worn.back()->count = kSaneLines + 1;
    assert(!left_out(&read, kOff, scene, model));
    f.worn.back()->count = 0;
    assert(!left_out(&read, kOff, scene, model));
}

}  // namespace

int main() {
    the_game_alone_writes_past_the_block();
    any_number_in_and_out(changed(), 256);
    the_rules();
    who_is_counted();
    std::puts("figure_lines_test: PASS (32 / 33 / 40 / 256 / 257 lines in and out in any order, twice; the changed bytes; who is counted)");
}
