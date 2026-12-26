// SPDX-License-Identifier: MIT
// gate: binder localAudio (client mixer voice gains, admission and sample references via generated bindings)
// Included once by audio.cpp. Only the mixer owns its buses, sample cache and current block.
// No calls to the main-thread service, managed handlers, logging or g_mu in a mixer callback.
namespace mix {
namespace gf = kiln::gate::functions;
namespace fn = gf::audio;

struct Layout {
    int64_t clip, cache, capacity, values, status, bus, list, count, flags, started, command_voice, command_bus,
        head, instances, next, container, store, entries, voice, voice2, voice3, entry_sound;
};
Layout L{};
gf::Subscription loads, voice, queue;
bool active = false; // main drain and callers, under g_mu
#ifdef KILN_AUDIO_MIXER_TEST
bool fake = false;
#else
constexpr bool fake = false;
#endif
bool listening() { return static_cast<bool>(loads); }

enum Stage { Staging, Waiting, Playing, Failed, Cancelled };
struct Layer {
    KilnSound id = 0;
    std::atomic<uint64_t> ticket{0}; // bus and generation-bearing voice id, before the game can take the command
};
struct Batch {
    explicit Batch(uint32_t n) : layers(n) {}
    std::vector<Layer> layers;
    std::atomic<Stage> stage{Staging};
    uint64_t deadline = 0;
    bool immediate = false;
    std::atomic<uint32_t> missing{0}, reason{0}; // the mixer names them, or the main thread when no mixer runs
    unsigned checks = 0; // mixer thread
    uint64_t retire = 0, retire_by = 0; // main thread, after the stop commands were submitted
};
struct Pin {
    KilnOwner owner = 0;
    uint8_t cue[16]{};
    std::vector<uint32_t> samples;
    std::atomic<uint32_t> state{1};
    std::atomic<bool> ending{false}, released{false};
    size_t retained = 0; // mixer thread
};
struct Track { uint32_t voice, clip; int64_t started; };
struct Plan {
    uint32_t music = 0;
    std::vector<uint32_t> mods;
    std::vector<std::shared_ptr<Batch>> batches;
    std::vector<std::shared_ptr<Pin>> pins;
};
std::atomic<std::shared_ptr<const Plan>> plan;
std::atomic<uint64_t> pass{0};
std::atomic<float> multiplier{1.f};
float gain() { return multiplier.load(std::memory_order_relaxed); }
std::mutex snapshots; // only for exchanging value snapshots, never across game calls
std::vector<Track> tracks;
// A command may reach the mixer before the next main-thread list of Kiln instances.
// Keep that exclusion until the generation-bearing voice has left the bus.
std::unordered_map<uint32_t, uint64_t> fresh;
std::atomic<uint64_t> generation{1};
thread_local Layer* arming = nullptr;
thread_local bool starting = false;

struct Block {
    uint64_t generation = 0;
    std::vector<uint32_t> paused, music;
    std::vector<Track> report;
};
thread_local Block block;

template<class T> T read(uintptr_t base, int64_t offset = 0) {
    T x{};
    if (base && offset >= 0) g_read(base + offset, &x, sizeof x);
    return x;
}

void on_queue(fn::queueAudio::BeforeEvent& ev) {
    if ((!arming && !starting) || ev.cancelled()) return;
    const uintptr_t cmd = reinterpret_cast<uintptr_t>(ev.command);
    if (read<uint32_t>(cmd) != 2) return; // start a resource voice
    const auto id = read<uint32_t>(cmd, L.command_voice);
    const auto bus = read<uint32_t>(cmd, L.command_bus);
    if (arming && !arming->ticket.load()) arming->ticket.store((uint64_t{bus} << 32) | id);
    if (starting) {
        std::lock_guard lock(snapshots);
        fresh[id] = pass.load() + 2;
    }
}

// A bus contains pointers only to voices it accepted, unlike the producer's instance pool.
template<class F> void visit(void* mixer, uint32_t bus, F visitor) {
    if (!bus) return;
    auto b = fn::busLookup::call(g_owner, mixer, bus);
    if (!b.ok() || !b.value) return;
    auto base = reinterpret_cast<uintptr_t>(b.value);
    auto list = read<uintptr_t>(base, L.list);
    auto count = read<uint64_t>(base, L.count);
    if (!list || count > (1u << 20)) return; // 20 index bits in a voice id
    for (uint64_t i = 0; i < count; ++i) {
        auto v = read<uintptr_t>(list, i * sizeof(uintptr_t));
        if (v) visitor(v, read<uint32_t>(v));
    }
}

int sample(void* mixer, uint32_t clip) {
    if (!clip) return 3;
    auto base = reinterpret_cast<uintptr_t>(mixer);
    auto index = fn::cacheIndex::call(g_owner, reinterpret_cast<void*>(base + L.cache), &clip);
    if (!index.ok() || index.value >= read<uint64_t>(base, L.capacity)) return -1;
    auto row = read<uintptr_t>(read<uintptr_t>(base, L.values), index.value * sizeof(uintptr_t));
    return row ? read<int32_t>(row, L.status) : -1;
}

void update_pin(void* mixer, Pin& p) {
    if (p.released.load()) return;
    if (p.ending.load()) {
        while (p.retained) {
            if (!fn::releaseSample::call(g_owner, mixer, p.samples[p.retained - 1]).ok()) return;
            --p.retained;
        }
        p.released.store(true);
        return;
    }
    if (p.state.load() != 1) return;
    while (p.retained < p.samples.size()) {
        auto h = p.samples[p.retained];
        if (!fn::retainSample::call(g_owner, mixer, h).ok() || sample(mixer, h) < 0) {
            p.state.store(0);
            return;
        }
        ++p.retained;
    }
    for (auto h : p.samples) {
        int state = sample(mixer, h);
        if (state < 0 || state == 3) { p.state.store(0); return; }
        if (state != 4) return;
    }
    p.state.store(2);
}

// Called between the command and render phases, even if the next render will fill several blocks.
// The mixer never sees a half-published group as ready. A command racing the current drain may
// first appear on its next pass. Only after that is absence from the bus a refusal.
template<class State>
void decide(Batch& batch, uint64_t now, State state) {
    auto stage = batch.stage.load();
    if (stage == Playing) return;
    if (stage == Waiting) {
        ++batch.checks;
        bool ready = true;
        uint32_t failed = 0;
        for (uint32_t i = 0; i < batch.layers.size(); ++i) {
            int s = state(i, batch.layers[i].ticket.load());
            if (s == 4) continue;
            ready = false;
            if (s < 0 && batch.checks == 1) continue;
            if (s < 0) failed = KILN_AUDIO_END_REFUSED;
            else if (s == 3) failed = KILN_AUDIO_END_NOT_FOUND;
            else if (batch.immediate || now >= batch.deadline) failed = KILN_AUDIO_END_TIMEOUT;
            if (failed) {
                batch.missing = i;
                batch.reason = failed;
                break;
            }
        }
        if (ready || failed) batch.stage.compare_exchange_strong(stage, ready ? Playing : Failed);
    }
    if (batch.stage.load() != Playing)
        for (auto& l : batch.layers)
            if (auto id = static_cast<uint32_t>(l.ticket.load())) block.paused.push_back(id);
}

bool contains(const std::vector<uint32_t>& list, uint32_t id) {
    return std::find(list.begin(), list.end(), id) != list.end();
}
float scale(uint32_t id, bool music, bool mod) { return id && music && !mod ? gain() : 1.f; }

void on_loads(const fn::updateLoads::AfterEvent& ev) {
    if (ev.unwinding() || ev.cancelled()) return;
    auto current = plan.load();
    block.generation = generation.load();
    block.paused.clear();
    block.music.clear();
    block.report.clear();
    if (!current) return;
    for (auto& pin : current->pins) update_pin(ev.mixer, *pin);
    for (auto& b : current->batches) {
        decide(*b, fade_clock(), [&](uint32_t, uint64_t pair) {
            int state = -1;
            visit(ev.mixer, static_cast<uint32_t>(pair >> 32), [&](uintptr_t v, uint32_t id) {
                if (id != static_cast<uint32_t>(pair)) return;
                const uint16_t flags = read<uint16_t>(v, L.flags);
                if (!(flags & (8u | 0x200u))) state = sample(ev.mixer, read<uint32_t>(v, L.clip));
            });
            return state;
        });
    }
    if (current->music) {
        visit(ev.mixer, current->music, [&](uintptr_t v, uint32_t id) {
            auto clip = read<uint32_t>(v, L.clip);
            // A resource-less voice is a stream (including sampler input). Kiln's new resources
            // use the synthetic namespace from native/services/assets/assets.h.
            if (!id || !clip || clip >= 0x70000000u || (read<uint16_t>(v, L.flags) & 8u)) return;
            block.report.push_back({id, clip, read<int64_t>(v, L.started)});
        });
        std::lock_guard lock(snapshots);
        const auto now = pass.load();
        // A stopped sound leaves the list of instances at once and the bus only after its fade.
        for (auto& t : block.report)
            if (contains(current->mods, t.voice)) fresh.try_emplace(t.voice, now + 2);
        std::erase_if(block.report, [&](const Track& t) {
            auto seen = fresh.find(t.voice);
            if (seen != fresh.end()) seen->second = now + 2;
            return seen != fresh.end();
        });
        std::erase_if(fresh, [now](const auto& pair) { return pair.second <= now; });
        for (auto& t : block.report) block.music.push_back(t.voice);
        tracks.swap(block.report);
    } else {
        std::lock_guard lock(snapshots);
        tracks.clear();
        fresh.clear();
    }
    pass.fetch_add(1);
}

void on_voice(fn::mixVoice::BeforeEvent& ev) {
    if (block.generation != generation.load(std::memory_order_relaxed)) return;
    auto id = read<uint32_t>(reinterpret_cast<uintptr_t>(ev.voice));
    if (contains(block.paused, id)) ev.cancel(false);
    else ev.gain *= scale(id, contains(block.music, id), false);
}

bool enable() {
    if (fake || listening()) return true;
    if (!g_api || !g_api->feature(KilnStr{"audio.mixer", 11})) return false;
    auto get = [](const char* name, int64_t& value) {
        return g_api->constant(KilnStr{name, std::strlen(name)}, &value) == KILN_OK && value >= 0;
    };
    if (!(get("audio/mix.clip", L.clip) &&
          get("audio/mix.cache", L.cache) &&
          get("audio/mix.capacity", L.capacity) &&
          get("audio/mix.values", L.values) &&
          get("audio/mix.command_bus", L.command_bus) &&
          get("audio/mix.bus", L.bus) &&
          get("audio/mix.command_voice", L.command_voice) &&
          get("audio/mix.flags", L.flags) &&
          get("audio/mix.started", L.started) &&
          get("audio/mix.list", L.list) &&
          get("audio/mix.count", L.count) &&
          get("audio/mix.status", L.status) &&
          get("audio/mix.container", L.container) &&
          get("audio/mix.store", L.store) &&
          get("audio/mix.head", L.head) &&
          get("audio/mix.next", L.next) &&
          get("audio/mix.instances", L.instances) &&
          get("audio/mix.entries", L.entries) &&
          get("audio/inst.voice", L.voice) && get("audio/inst.voice2", L.voice2) &&
          get("audio/inst.voice3", L.voice3) && get("audio/vib.entry_sound", L.entry_sound))) return false;
    auto q = fn::queueAudio::before(g_owner, &on_queue, 0, KILN_GF_SUB_NO_CALLER);
    auto v = fn::mixVoice::before(g_owner, &on_voice, 0, KILN_GF_SUB_NO_CALLER);
    auto l = fn::updateLoads::after(g_owner, &on_loads, 0, KILN_GF_SUB_NO_CALLER);
    if (!q || !v || !l) return false;
    queue = std::move(q);
    voice = std::move(v);
    loads = std::move(l);
    return true;
}
void disable() {
    plan.store(nullptr);
    loads.reset();
    voice.reset();
    queue.reset();
    ++generation;
    std::lock_guard lock(snapshots);
    fresh.clear();
    tracks.clear();
}
} // namespace mix
