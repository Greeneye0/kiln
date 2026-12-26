// SPDX-License-Identifier: MIT
// gate: binder localAudio (client sound resources and instances behind the kiln.audio owner queue)
// Included by audio.cpp. The audio service owns requests under g_mu. The mixer sees only mix::plan.
struct Hold {
    KilnOwner owner;
    float volume;
    int64_t up;
    uint64_t until;
    bool menu;
};
KilnHandle next_token = 1;
std::unordered_map<KilnHandle, Hold> holds;
std::unordered_map<KilnHandle, std::shared_ptr<mix::Pin>> pins;
std::vector<std::shared_ptr<mix::Batch>> batches;
std::vector<KilnAudioTrack> current_tracks;
Entry attenuation;
uint64_t observe_until = 0, next_look = 0;
constexpr uint64_t kObserveNs = 5'000'000'000; // a mod that shows the tracks may look only every few seconds
constexpr uint64_t kLookNs = 100'000'000;      // the names behind the snapshot cost a walk and resource reads

void retarget(int64_t duration) {
    float target = 1;
    for (auto& [_, h] : holds) target = std::min(target, h.volume);
    if (target == attenuation.volume) return;
    const auto now = fade_clock();
    attenuation.fade_from = volume_at(attenuation, now);
    attenuation.fade_start = now;
    attenuation.fade_ns = duration;
    attenuation.volume = target;
    mix::multiplier.store(volume_at(attenuation, now));
}
void sweep_holds(bool leaving) {
    const auto now = fade_clock();
    int64_t up = 0;
    std::erase_if(holds, [&](const auto& pair) {
        auto& h = pair.second;
        if ((!leaving || h.menu) && (!h.until || now < h.until) && !kiln::retire::gone(h.owner)) return false;
        if (h.volume == attenuation.volume) up = std::max(up, h.up);
        return true;
    });
    retarget(up);
    bool done;
    mix::multiplier.store(volume_at(attenuation, now, &done));
    if (done) attenuation.fade_ns = 0;
}
void leave_music() { sweep_holds(true); }
KilnHandle KILN_CALL hold_music(KilnOwner owner, float volume, int64_t down, int64_t up, int64_t timeout, uint32_t menu) {
    if (!std::isfinite(volume) || down < 0 || up < 0 || timeout < 0) return 0;
    std::lock_guard lk(g_mu);
    if (kiln::retire::gone(owner) || !mix::enable()) return 0;
    auto id = next_token++;
    holds.emplace(id, Hold{owner, std::clamp(volume, 0.f, 1.f), up, timeout ? fade_clock() + timeout : 0, menu != 0});
    retarget(down);
    mix::active = true;
    return id;
}
void KILN_CALL release_music(KilnHandle id) {
    std::lock_guard lk(g_mu);
    auto removed = holds.extract(id);
    if (removed) retarget(removed.mapped().up);
}
uint32_t KILN_CALL music_held(KilnHandle id) {
    std::lock_guard lk(g_mu);
    return holds.contains(id);
}
size_t KILN_CALL music_read(float* gain, KilnAudioTrack* out, size_t cap) {
    std::lock_guard lk(g_mu);
    if (!mix::enable()) return SIZE_MAX;
    mix::active = true;
    observe_until = fade_clock() + kObserveNs;
    if (gain) *gain = mix::gain();
    if (out) std::copy_n(current_tracks.begin(), std::min(cap, current_tracks.size()), out);
    return current_tracks.size();
}

bool zero16(const uint8_t*);
bool parse_play(const KilnAudioPlay& r, KilnOwner owner, Entry& e) {
    if (r.size < sizeof r || r.scene >= KILN_AUDIO_SCENES || zero16(r.cue) || !std::isfinite(r.volume) ||
        ((r.flags & KILN_AUDIO_FOLLOW) && !r.entity) || ((r.flags & KILN_AUDIO_AT) &&
        !(std::isfinite(r.position.x) && std::isfinite(r.position.y) && std::isfinite(r.position.z)))) return false;
    e.owner = owner;
    e.req_flags = r.flags;
    std::memcpy(e.guid, r.cue, 16);
    e.scene = r.scene;
    e.entity = r.entity;
    e.position = r.position;
    e.volume = std::clamp(r.volume, 0.f, 1.f);
    e.verify_radius = r.verify_radius > 0 ? r.verify_radius : 10.f;
    e.fade_in = std::max<int64_t>(0, r.fade_in_ns);
    return true;
}
KilnResult KILN_CALL play_group(KilnOwner owner, const KilnAudioPlay* req, uint32_t n, int64_t wait, KilnSound* ids) {
    if (!req || !ids || !n || wait < 0 || n > kMaxLive) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<Entry> parsed(n);
    // Observed scene voice counts (docs/re/audio.md). The game decides which starts it admits.
    constexpr uint32_t observed[KILN_AUDIO_SCENES] = {8, 128, 128, 128, 128, 32, 2};
    uint32_t counts[KILN_AUDIO_SCENES]{};
    for (uint32_t i = 0; i < n; ++i) {
        if ((req[i].flags & KILN_AUDIO_MUSIC_SLOT) || !parse_play(req[i], owner, parsed[i])) return KILN_ERR_INVALID_ARGUMENT;
        auto scene = req[i].scene;
        if (++counts[scene] == observed[scene] + 1)
            KA_W("audio: group exceeds the %u voices seen on %s. The game may refuse a layer.",
                 observed[scene], kSceneNames[scene]);
    }
    std::lock_guard lk(g_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (n > kMaxLive - g_live || !mix::enable()) return KILN_ERR_UNAVAILABLE;
    auto b = std::make_shared<mix::Batch>(n);
    b->deadline = fade_clock() + wait;
    b->immediate = wait == 0;
    for (uint32_t i = 0; i < n; ++i) {
        auto& e = parsed[i];
        ids[i] = b->layers[i].id = e.id = g_next++;
        if (!g_next) ++g_next;
        e.group = ids[0];
        e.queued_ms = now_ms();
        g_entries.emplace(e.id, e);
    }
    g_live += n;
    batches.push_back(std::move(b));
    mix::active = true;
    return KILN_OK;
}
void KILN_CALL stop_group(KilnSound first) {
    if (!first) return;
    std::lock_guard lk(g_mu);
    std::vector<Entry*> running;
    for (auto& [_, e] : g_entries) {
        if (e.group != first || final_state(e.state) || e.stop_req) continue;
        e.stop_req = true;
        e.stop_fade = 0;
        if (e.state == KILN_SOUND_PLAYING) running.push_back(&e);
    }
    for (auto& b : batches) {
        if (b->layers.front().id != first) continue;
        b->stage.store(mix::Cancelled);
        return;
    }
    // After admission the start hooks can be asleep. Publish the whole stop before submitting
    // the first individual stop, so a command drain cannot leave a sibling playing alone.
    if (running.empty() || !mix::enable()) return;
    auto stop = std::make_shared<mix::Batch>(static_cast<uint32_t>(running.size()));
    for (size_t i = 0; i < running.size(); ++i) {
        stop->layers[i].id = running[i]->id;
        stop->layers[i].ticket.store(running[i]->ticket);
    }
    stop->stage.store(mix::Cancelled);
    batches.push_back(std::move(stop));
    mix::active = true;
}
KilnHandle KILN_CALL preload(KilnOwner owner, const uint8_t cue[16]) {
    if (!cue || zero16(cue)) return 0;
    std::lock_guard lk(g_mu);
    if (kiln::retire::gone(owner) || !mix::enable()) return 0;
    auto& p = pins[next_token];
    p = std::make_shared<mix::Pin>();
    p->owner = owner;
    std::memcpy(p->cue, cue, 16);
    mix::active = true;
    return next_token++;
}
void KILN_CALL release_preload(KilnHandle id) {
    std::lock_guard lk(g_mu);
    if (auto it = pins.find(id); it != pins.end()) it->second->ending = true;
}
uint32_t KILN_CALL load_state(KilnHandle id) {
    std::lock_guard lk(g_mu);
    auto it = pins.find(id);
    return it == pins.end() || it->second->ending ? 0 : it->second->state.load();
}
// Snapshot resources on the main thread. Never walk the game's instance list on the mixer.
void* resource_store() { return reinterpret_cast<void*>(mix::read<uintptr_t>(g_sys.load(), mix::L.store)); }
bool resource_guid(void* store, uint32_t handle, uint32_t type, uint8_t* out) {
    struct { uint32_t error, zero; KilnAssetKey key; uint64_t reserved; } result{};
    if (!store || !handle || !mix::gf::assets::resourceKeyOf::call(g_owner, &result, store, handle).ok() ||
        result.error || result.key.type != type) return false;
    std::memcpy(out, result.key.guid, 16);
    return true;
}
constexpr uint32_t kClipType = 0xdf74e485u; // keen::SoundResource

bool resolve_takes(mix::Pin& p) {
    if (!g_assets || g_assets->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof(void*) ||
        !g_assets->resource_data) return false;
    auto store = resource_store();
    if (!store) return false;
    KilnAssetKey key{};
    key.type = kContainerType;
    std::memcpy(key.guid, p.cue, 16);
    const void* bytes = nullptr;
    size_t size = 0;
    if (g_assets->resource_data(&key, &bytes, &size) != KILN_OK || !bytes) return false;
    // BlobArray<variant> with self-relative offsets. Only a direct SoundEntry has the sound GUID.
    auto base = reinterpret_cast<uintptr_t>(bytes);
    auto span = [size](int64_t at, size_t n) { return at >= 0 && size_t(at) <= size && n <= size - size_t(at); };
    auto at = mix::L.entries;
    if (!span(at, 8)) return false;
    const uint32_t n = mix::read<uint32_t>(base, at + 4);
    const auto rel = mix::read<int32_t>(base, at);
    at += rel;
    if (!n || !rel || !span(at, size_t(n) * 12)) return false;
    for (uint32_t i = 0; i < n; ++i, at += 12) {
        if (mix::read<uint32_t>(base, at) != 0x0dc2f2cdu) return false; // SoundEntry variant
        auto off = mix::read<int32_t>(base, at + 4);
        auto guid = at + 4 + off + mix::L.entry_sound;
        alignas(16) struct { KilnAssetKey key; uint64_t reserved; } sample{};
        sample.key.type = kClipType;
        if (!off || !span(guid, 16) || !g_read(base + guid, sample.key.guid, 16)) return false;
        uint32_t h = 0;
        if (!mix::gf::assets::resourceByKey::call(g_owner, &h, store, &sample).ok() || !h) return false;
        if (!mix::contains(p.samples, h)) p.samples.push_back(h);
    }
    return true;
}
void collect_tracks() {
    std::vector<mix::Track> snapshot;
    {
        std::lock_guard lk(mix::snapshots);
        snapshot = mix::tracks;
    }
    current_tracks.clear();
    if (snapshot.empty()) return;
    auto store = resource_store();
    const auto sys = g_sys.load();
    const auto clock = mix::fn::soundClock::call(g_owner);
    auto& l = mix::L;
    std::unordered_map<uint32_t, uint32_t> cue;
    auto node = mix::read<uintptr_t>(sys, l.head);
    auto count = mix::read<uint64_t>(sys, l.instances);
    while (node && count--) {
        cue[mix::read<uint32_t>(node, l.voice)] = mix::read<uint32_t>(node, l.container);
        node = mix::read<uintptr_t>(node, l.next);
    }
    for (auto& t : snapshot) {
        KilnAudioTrack row{};
        if (!resource_guid(store, t.clip, kClipType, row.clip)) continue;
        resource_guid(store, cue[t.voice], kContainerType, row.cue);
        if (clock.ok() && t.started > 0 && clock.value >= t.started) row.age_ns = clock.value - t.started;
        read_track_name(row.clip, row.name);
        current_tracks.push_back(row);
    }
}
void publish_music() {
    const bool observe = !holds.empty() || attenuation.fade_ns || fade_clock() < observe_until;
    if (!observe && batches.empty() && pins.empty()) {
        mix::disable();
        current_tracks.clear();
        mix::active = false;
        return;
    }
    auto next = std::make_shared<mix::Plan>();
    next->batches = batches;
    for (auto& [_, p] : pins)
        if (!p->samples.empty()) next->pins.push_back(p);
    if (observe && !mix::fake && g_sys.load() && g_scenes_ok.load()) {
        auto sys = reinterpret_cast<void*>(g_sys.load());
        auto scene = mix::fn::sceneLookup::call(g_owner, sys, g_scenes[KILN_AUDIO_SCENE_MUSIC].load());
        if (scene.ok()) next->music = mix::read<uint32_t>(reinterpret_cast<uintptr_t>(scene.value), mix::L.bus);
        for (auto& [_, e] : g_entries) {
            if (!e.instance || e.scene != KILN_AUDIO_SCENE_MUSIC || final_state(e.state)) continue;
            auto inst = mix::fn::instanceLookup::call(g_owner, sys, e.instance);
            if (inst.ok() && inst.value) {
                auto base = reinterpret_cast<uintptr_t>(inst.value);
                for (auto at : {mix::L.voice, mix::L.voice2, mix::L.voice3})
                    if (auto id = mix::read<uint32_t>(base, at)) next->mods.push_back(id);
            }
        }
    }
    auto old = mix::plan.load();
    if (!old || old->music != next->music || old->mods != next->mods ||
        old->batches != next->batches || old->pins != next->pins) mix::plan.store(std::move(next));
}

// Without an output device the game's mixer makes no passes, so nobody would decide a waiting group or see its stop.
constexpr uint64_t kNoMixerNs = 2'000'000'000;

// Stop all admitted instances before retiring the barrier. The cached block can still be rendering.
bool step_batch(mix::Batch& b, bool client_tick, uintptr_t world) {
    if (b.retire) return mix::pass.load() >= b.retire || fade_clock() >= b.retire_by;
    auto entry = [&](uint32_t i) -> Entry& { return g_entries.at(b.layers[i].id); };
    bool stopped = false, follows = false;
    for (auto& l : b.layers) {
        auto& e = g_entries.at(l.id);
        stopped |= e.stop_req;
        follows |= (e.req_flags & KILN_AUDIO_FOLLOW) != 0;
    }
    auto stage = b.stage.load();
    if (stopped) stage = b.stage = mix::Cancelled;
    if (stage == mix::Staging) {
        if ((follows && !client_tick) || !g_sys.load() || !g_scenes_ok.load()) {
            if (!b.immediate && fade_clock() < b.deadline) return false;
            if (follows && !client_tick && now_ms() - entry(0).queued_ms < kPendingTimeoutMs && b.immediate) return false;
            b.reason = KILN_AUDIO_END_NO_SYSTEM;
            stage = b.stage = mix::Failed;
        } else {
            publish_music(); // before even the first command can reach the game
            for (uint32_t i = 0; i < b.layers.size(); ++i) {
                auto& e = entry(i);
                auto& layer = b.layers[i];
                mix::arming = &layer;
                start_sound(e, client_tick, world);
                mix::arming = nullptr;
                if (mix::fake) layer.ticket.store(e.instance);
                if (e.state != KILN_SOUND_PLAYING || !layer.ticket.load()) {
                    b.missing = i;
                    b.reason = e.reason ? e.reason : uint32_t(KILN_AUDIO_END_REFUSED);
                    stage = b.stage = mix::Failed;
                    break;
                }
                e.state = KILN_SOUND_PENDING;
            }
            if (stage == mix::Staging) {
                b.stage.store(mix::Waiting);
                return false;
            }
        }
    }
    if (stage == mix::Waiting) {
        if (fade_clock() < b.deadline + kNoMixerNs) {
            // The mixer may let them go before the next drain, so what was asked for meanwhile is applied now.
            for (uint32_t i = 0; i < b.layers.size(); ++i) {
                auto& e = entry(i);
                if (!e.fade_in) step_volume(e);
                step_pitch(e);
                step_position(e, client_tick, world); // an entity gone by now ends its layer after the start
            }
            return false;
        }
        if (b.stage.compare_exchange_strong(stage, mix::Failed)) { // else the mixer decided just now
            stage = mix::Failed;
            b.missing = 0;
            b.reason = KILN_AUDIO_END_NO_SYSTEM;
        }
    }
    if (stage == mix::Cancelled) publish_music();
    for (uint32_t i = 0; i < b.layers.size(); ++i) {
        auto& e = entry(i);
        if (stage == mix::Playing) {
            e.state = KILN_SOUND_PLAYING;
            e.ticket = b.layers[i].ticket.load();
            e.started_ms = now_ms();
            if (e.fade_in) e.fade_start = fade_clock();
        } else {
            if (e.instance) g_sound_stop(e.instance, 0);
            if (stage == mix::Failed && i == b.missing) finish(e, KILN_SOUND_FAILED, b.reason);
            else finish(e, KILN_SOUND_STOPPED, KILN_AUDIO_END_STOPPED);
        }
    }
    if (stage == mix::Playing || mix::fake ||
        std::none_of(b.layers.begin(), b.layers.end(), [](auto& l) { return l.ticket.load() != 0; })) return true;
    b.retire = mix::pass.load() + 2;
    b.retire_by = fade_clock() + kNoMixerNs;
    return false;
}
void drain_music(bool client_tick, uintptr_t world) {
    sweep_holds(false);
    std::erase_if(pins, [](auto& kv) {
        auto& p = *kv.second;
        if (kiln::retire::gone(p.owner)) p.ending = true;
        if (p.ending) return p.samples.empty() || p.released.load();
        // A mod's load can ask before the game has made its sound system. That is no missing cue.
        if (p.samples.empty() && p.state == 1 && g_sys.load() && !resolve_takes(p)) {
            p.samples.clear();
            p.state = 0;
        }
        return false;
    });
    // The holds need only the mixer's own snapshot. Its rows get names while somebody reads them.
    const auto now = fade_clock();
    if (mix::fake || !g_sys.load() || now >= observe_until) {
        current_tracks.clear();
        next_look = 0;
    } else if (now >= next_look) {
        collect_tracks();
        next_look = now + kLookNs;
    }
    for (auto it = batches.begin(); it != batches.end(); ) {
        if (step_batch(**it, client_tick, world)) it = batches.erase(it);
        else ++it;
    }
}
#ifdef KILN_AUDIO_MIXER_TEST
namespace mix {
void simulate(std::initializer_list<int> states) {
    block.paused.clear();
    for (auto& b : plan.load()->batches)
        decide(*b, fade_clock(), [&](uint32_t i, uint64_t) { return states.begin()[i]; });
    ++pass;
}
size_t blocked_count() { return block.paused.size(); }
}
#endif
