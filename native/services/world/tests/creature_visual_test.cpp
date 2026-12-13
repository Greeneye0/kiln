// SPDX-License-Identifier: MIT
#include "../creature_visual.h"
#include <atomic>
#include <cassert>
#include <cstdio>
#include <latch>
#include <thread>
#include <vector>

using namespace kw::attachments;

struct Host {
    VisualRig rig{{1100, 3, 12, 0}, {1}, 6};
    bool rig_busy = false;
    bool dead = false, loaded = true, qualified = true, refuse_destroy = false, refuse_create = false, unreadable = false;
    uint32_t next = 1200;
    struct Child { uint32_t generation; VisualGuid model; DeathLink link; };
    std::map<uint32_t, Child> children;
    Identity slots(KilnOwner owner, const VisualRig& r, uint64_t& out) const {
        if (!qualified || owner != 17 || !loaded || dead || !same(r.key, rig.key) || rig.graph != r.graph)
            return Identity::Gone;
        if (rig_busy) return Identity::Unknown;
        out = rig.slots;
        return Identity::Alive;
    }
    uint32_t create(Key parent, const VisualGuid& model) {
        if (refuse_create) return 0;
        return create_visual(parent, model, 71, 72, 73, [&](const kvis::seh::CreateEntitySpec& spec) {
            assert(spec.parent_entity_id == parent.entity && spec.comp_count == 3);
            assert(spec.comps[0].hash == 71 && spec.comps[0].size == sizeof(DeathLink));
            auto link = *static_cast<const DeathLink*>(spec.comps[0].data);
            assert(link.parent == parent.entity && link.on_death);
            assert(spec.comps[1].hash == 72 && spec.comps[1].size == 1);
            assert(spec.comps[2].hash == 73 && spec.comps[2].size == 1);
            VisualGuid sent{};
            std::copy_n(spec.template_guid, sent.size(), sent.begin());
            assert(sent == model);
            children.emplace(++next, Child{5, sent, link});
            return next;
        });
    }
    Identity identify(Key& key, Key parent, const VisualGuid& model) {
        auto i = children.find(key.entity);
        const auto opened = unreadable ? KILN_ERR_UNAVAILABLE : i == children.end() ? KILN_ERR_NOT_FOUND : KILN_OK;
        const auto identity = visual_identity(opened, i == children.end() ? 0 : i->second.generation, key.generation);
        if (identity != Identity::Alive || key.generation) return identity;
        if (!matches_create(parent, model, i->second.model, i->second.link, sizeof(DeathLink))) return Identity::Gone;
        key.generation = i->second.generation;
        return Identity::Alive;
    }
    void destroy(Key child, Key) {
        if (!refuse_destroy) children.erase(child.entity);
    }
};

// Kiln never destroys what it cannot prove is its own child, and keeps tracking it.
static void unverified_children() {
    Host host;
    CreatureVisuals store;
    auto step = [&] { store.step(host); };
    // The create ran, but before verification its id holds another template: not ours, never destroyed.
    auto stray = store.set(host, 17, host.rig, {2}, 2, 0);
    step();
    assert(host.children.size() == 1 && store.status(17, stray) == KILN_ATTACH_PENDING);
    host.children.begin()->second.model = {9};
    step();
    assert(host.children.size() == 1 && store.status(17, stray) == KILN_ATTACH_ENDED);
    // The same for an id now parented elsewhere.
    host.children.clear();
    auto moved = store.set(host, 17, host.rig, {2}, 2, 0);
    step();
    host.children.begin()->second.link.parent++;
    step();
    assert(host.children.size() == 1 && store.status(17, moved) == KILN_ATTACH_ENDED);
    host.children.clear();
    auto unlinked = store.set(host, 17, host.rig, {2}, 2, 0);
    step();
    host.children.begin()->second.link.on_death = 0;
    step();
    assert(host.children.size() == 1 && store.status(17, unlinked) == KILN_ATTACH_ENDED);
    // An open with no incarnation after coverage loss is conclusive. Do not
    // retain the ID until a later birth with the same template and link.
    for (bool confirmed : {false, true}) {
        host.children.clear();
        auto lost = store.set(host, 17, host.rig, {2}, 2, 0);
        step();
        if (confirmed) step();
        host.children.begin()->second.generation = 0;
        host.qualified = false;
        step();
        assert(host.children.size() == 1 && store.status(17, lost) == KILN_ATTACH_ENDED);
        host.children.begin()->second.generation = 6;
        step();
        assert(host.children.size() == 1);
        host.qualified = true;
    }
    // An unreadable child is neither destroyed nor forgotten while its removal waits.
    host.children.clear();
    auto kept = store.set(host, 17, host.rig, {2}, 2, 0);
    step(); step();
    assert(store.status(17, kept) == KILN_ATTACH_ACTIVE);
    host.unreadable = true;
    assert(store.remove(17, kept) && !store.remove(17, kept));
    assert(!store.set(host, 17, host.rig, {3}, 1, kept));  // no change while it ends
    step(); step(); step();
    assert(host.children.size() == 1 && store.status(17, kept) == KILN_ATTACH_ENDING);
    host.unreadable = false;
    step(); step();
    assert(host.children.empty() && store.status(17, kept) == KILN_ATTACH_ENDED);
    // An unreadable new child stays pending: no second create and no premature Active.
    auto waiting = store.set(host, 17, host.rig, {2}, 2, 0);
    step();
    host.unreadable = true;
    step(); step();
    assert(host.children.size() == 1 && store.status(17, waiting) == KILN_ATTACH_PENDING);
    host.unreadable = false;
    step();
    assert(host.children.size() == 1 && store.status(17, waiting) == KILN_ATTACH_ACTIVE);
    std::puts("creature visuals unverified children passed");
}

static void busy_rig() {
    Host host;
    CreatureVisuals store;
    auto step = [&] { store.step(host); };
    auto handle = store.set(host, 17, host.rig, {2}, 2, 0);
    host.rig_busy = true;
    assert(!store.set(host, 17, host.rig, {3}, 1, 0));
    step();
    assert(host.children.empty() && store.status(17, handle) == KILN_ATTACH_PENDING);
    host.rig_busy = false;
    step(); step();
    host.rig_busy = true;
    step();
    assert(host.children.size() == 1 && store.status(17, handle) == KILN_ATTACH_ACTIVE);
    assert(store.remove(17, handle));
    step(); step();
    assert(host.children.empty() && store.status(17, handle) == KILN_ATTACH_ENDED);
}

static void replacement_slot_lost() {
    Host host;
    CreatureVisuals store;
    auto step = [&] { store.step(host); };
    auto handle = store.set(host, 17, host.rig, {2}, 2, 0);
    step(); step();
    const auto original = host.children.begin()->first;
    assert(store.set(host, 17, host.rig, {3}, 1, handle));
    host.rig.slots = 4; // only the requested slot disappeared before create
    step();
    assert(store.status(17, handle) == KILN_ATTACH_ACTIVE && host.children.contains(original));
    host.rig.slots = 6;
    assert(store.set(host, 17, host.rig, {3}, 1, handle));
    step();
    assert(host.children.size() == 2);
    host.rig.slots = 4; // this time the create ran, but the slot vanished before confirmation
    host.refuse_destroy = true;
    step();
    host.rig.slots = 6;
    host.refuse_destroy = false;
    step(); step();
    assert(store.status(17, handle) == KILN_ATTACH_ACTIVE && host.children.size() == 1 && host.children.contains(original));
    assert(store.set(host, 17, host.rig, {3}, 1, handle));
    step(); step(); step();
    assert(store.status(17, handle) == KILN_ATTACH_ACTIVE && !host.children.contains(original));
}

// The program steps on a job worker while tick-thread code requests: a wrap stage or a system hook callback on the tick
// thread passes kiln.world's tick check mid-step. The table must stay consistent (the TSan build checks the access).
static void concurrent_requests() {
    Host host;
    CreatureVisuals store;
    std::vector<KilnHandle> handles{store.set(host, 17, host.rig, {2}, 2, 0)};
    assert(handles.front());
    std::atomic<bool> stop{false};
    std::latch first_create{1};
    std::thread program([&] {
        store.step(host);
        assert(!host.children.empty());
        first_create.count_down();
        do { store.step(host); } while (!stop.load());
    });
    first_create.wait();
    for (int i = 0; i < 400; ++i) {
        const auto handle = store.set(host, 17, host.rig, {2}, 2, 0);
        assert(handle);
        handles.push_back(handle);
        (void)store.status(17, handle);
        if (i % 3 == 0) (void)store.set(host, 17, host.rig, {3}, 1, handle);
        if (i % 2 == 0) (void)store.remove(17, handle);
    }
    stop.store(true);
    program.join();
    for (const auto handle : handles) (void)store.remove(17, handle);
    for (int i = 0; i < 4; ++i) store.step(host);
    for (const auto handle : handles) assert(store.status(17, handle) == KILN_ATTACH_ENDED);
    assert(host.children.empty());
    std::puts("creature visuals concurrent requests passed");
}

int main() {
    Host host;
    CreatureVisuals store;
    auto attach = [&] { return store.set(host, 17, host.rig, {2}, 2, 0); };
    auto step = [&] { store.step(host); };
    assert(!store.set(host, 17, host.rig, {2}, 3, 0));
    assert(!store.set(host, 17, host.rig, {2}, 36, 0));
    assert(!store.set(host, 17, host.rig, {}, 2, 0));
    auto first = attach();
    assert(first && store.status(17, first) == KILN_ATTACH_PENDING);
    step(); step();
    assert(host.children.size() == 1 && store.status(17, first) == KILN_ATTACH_ACTIVE);
    assert(!store.remove(18, first) && !store.set(host, 18, host.rig, {3}, 1, first));
    assert(!store.set(host, 17, host.rig, {3}, 0, first));
    assert(store.status(17, first) == KILN_ATTACH_ACTIVE);
    assert(store.set(host, 17, host.rig, {3}, 1, first) == first);
    step(); step(); step();
    assert(host.children.size() == 1 && host.children.begin()->second.model[0] == 3);
    assert(store.remove(17, first));
    host.refuse_destroy = true;
    step();
    assert(store.status(17, first) == KILN_ATTACH_ENDING);
    host.refuse_destroy = false;
    step(); step();
    assert(host.children.empty() && store.status(17, first) == KILN_ATTACH_ENDED);

    auto cancel = attach();
    assert(store.remove(17, cancel));
    step();
    assert(host.children.empty() && store.status(17, cancel) == KILN_ATTACH_ENDED);
    auto kept = attach();
    assert(kept && !store.set(host, 17, host.rig, {3}, 1, kept));
    step(); step();
    host.refuse_create = true;
    assert(store.set(host, 17, host.rig, {3}, 1, kept));
    step();
    assert(store.status(17, kept) == KILN_ATTACH_ACTIVE && host.children.begin()->second.model[0] == 2);
    host.refuse_create = false;
    assert(store.set(host, 17, host.rig, {3}, 1, kept));
    step();
    assert(host.children.size() == 2);
    assert(store.remove(17, kept));
    step(); step();
    assert(host.children.empty());
    auto lost = attach();
    step(); step();
    host.rig.slots = 0;
    step(); step();
    assert(host.children.empty() && store.status(17, lost) == KILN_ATTACH_ENDED);
    host.rig.slots = 6;
    lost = attach();
    step(); step();
    host.children.clear(); // the engine removed the child
    step();
    assert(store.status(17, lost) == KILN_ATTACH_ENDED);
    auto old = attach();
    step();
    host.loaded = false; // unload while the create is still pending verification
    step(); step();
    assert(host.children.empty() && !attach());
    host.loaded = true;
    auto restored = attach();
    step(); step();
    assert(restored != old && !store.remove(17, old));
    host.dead = true;
    step(); step();
    assert(host.children.empty() && !attach());
    host.dead = false;
    auto prior = attach();
    step(); step();
    ++host.rig.key.generation;
    step(); step();
    assert(host.children.empty() && !store.set(host, 17, host.rig, {3}, 1, prior));
    // The owned record brings back a new incarnation. Only the mod can request a new child.
    step();
    assert(host.children.empty() && store.status(17, prior) == KILN_ATTACH_ENDED);
    assert(attach());
    step(); step();
    ++host.children.begin()->second.generation;
    host.qualified = false;
    step(); step();
    assert(host.children.size() == 1); // never destroy a reused child
    host.qualified = true;
    host.children.clear();
    auto end = attach();
    step(); step();
    store.world_stopping();
    ++host.rig.key.world;
    assert(!store.remove(17, end) && store.status(17, end) == KILN_ATTACH_ENDED);
    host.children.clear();
    assert(attach() != end);
    host.rig.graph[0] = 4; // changed before the command runs
    step();
    assert(host.children.empty());
    std::puts("creature visuals lifecycle passed");
    unverified_children();
    replacement_slot_lost();
    busy_rig();
    concurrent_requests();
}
