// SPDX-License-Identifier: MIT
// The managed mod reads requests on its ordinary Pre. Its replies and event snapshots wait for
// the script's own world tick. Nothing calls either runtime or touches a Lua state under this lock.
#pragma once
#include "library_api.h"
#include <algorithm>
#include <chrono>
#include <cstring>
#include <deque>
#include <map>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>

namespace emf::lua {

class LibraryExchange {
public:
    static constexpr size_t max_bytes = 16384;
    static constexpr size_t max_pending = 32;
    static constexpr size_t max_listeners = 64;
    static constexpr uint32_t server = 0, client = 2;
    static uint64_t now_ms() {
        using namespace std::chrono;
        return static_cast<uint64_t>(duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count());
    }
    struct Delivery {
        uint64_t ticket;
        uint64_t endpoint;
        std::string value;
        const char* error = nullptr;
    };
    struct Subscription {
        std::string name;
        uint32_t major, world;
        uint64_t after;
    };

private:
    struct Endpoint {
        uint32_t world, major;
        bool hook;
        std::string name;
    };
    struct Call {
        uint64_t endpoint, script, deadline;
        uint32_t world;
        std::string caller, input;
        bool taken = false;
        std::optional<Delivery> result = std::nullopt;
    };
    struct Notice {
        uint64_t endpoint, sequence;
        std::string value;
    };
    std::mutex lock_;
    uint64_t sequence_ = 0;
    uint64_t epochs_[3] = {1, 0, 1};
    std::map<uint64_t, Endpoint> endpoints_;
    std::map<uint64_t, Call> calls_;
    std::deque<Notice> notices_[3];
    // Per-world snapshots survive a busy script's turn, bounded by the next tick.
    std::deque<Notice> current_[3];
    static constexpr size_t max_inflight = 512, max_notices = 256;
    static bool valid_world(uint32_t world) { return world == server || world == client; }
    static bool valid(LibraryText s) { return s.ptr && s.size && s.size <= max_bytes; }

    void retire_locked(uint64_t endpoint) {
        const auto it = endpoints_.find(endpoint);
        if (it == endpoints_.end()) return;
        const uint32_t world = it->second.world;
        endpoints_.erase(it);
        std::erase_if(notices_[world], [endpoint](const Notice& n) { return n.endpoint == endpoint; });
        for (auto& [ticket, call] : calls_) {
            if (call.endpoint == endpoint && !call.result) {
                call.taken = true;
                call.result = Delivery{ticket, endpoint, {}, "provider_unloaded"};
            }
        }
    }

    void reset(uint32_t world) {
        if (!valid_world(world)) return;
        std::lock_guard guard(lock_);
        ++epochs_[world];
        notices_[world].clear();
        current_[world].clear();
        std::erase_if(calls_, [world](const auto& row) { return row.second.world == world; });
        std::erase_if(endpoints_, [world](const auto& row) { return row.second.world == world; });
    }

    uint64_t offer(uint32_t world, uint64_t epoch, LibraryText name, uint32_t major, uint32_t hook) {
        if (!valid_world(world) || !valid(name) || name.size > 192 || !major || hook > 1) return 0;
        const std::string_view key(name.ptr, name.size);
        std::lock_guard guard(lock_);
        if (epochs_[world] != epoch || endpoints_.size() >= 4096) return 0;
        for (const auto& [id, entry] : endpoints_)
            if (entry.world == world && entry.major == major && entry.name == key) return 0;
        endpoints_.emplace(++sequence_, Endpoint{world, major, hook != 0, std::string(key)});
        return sequence_;
    }

    int32_t take(uint64_t endpoint, LibraryRequest* out, char* buffer, uint32_t capacity) {
        std::lock_guard guard(lock_);
        const uint64_t now = now_ms();
        for (auto& [ticket, call] : calls_) {
            if (call.endpoint != endpoint || call.taken) continue;
            // A paused provider may resume before Lua has a chance to cancel its expired calls.
            if (now >= call.deadline) {
                call.taken = true;
                call.result = Delivery{ticket, endpoint, {}, "timeout"};
                continue;
            }
            if (!buffer || !out || capacity < call.caller.size() + call.input.size()) return -1;
            *out = {ticket, static_cast<uint32_t>(call.caller.size()), static_cast<uint32_t>(call.input.size())};
            std::memcpy(buffer, call.caller.data(), call.caller.size());
            std::memcpy(buffer + call.caller.size(), call.input.data(), call.input.size());
            call.taken = true;
            return 1;
        }
        return 0;
    }

    int32_t reply(uint64_t endpoint, uint64_t ticket, LibraryText json, bool failed) {
        std::lock_guard guard(lock_);
        const auto it = calls_.find(ticket);
        if (it == calls_.end() || !it->second.taken || it->second.endpoint != endpoint ||
            !endpoints_.contains(endpoint) || it->second.result) return 0;
        auto& call = it->second;
        if (failed || !valid(json)) call.result = Delivery{ticket, endpoint, {}, "provider_error"};
        else call.result = Delivery{ticket, endpoint, std::string(json.ptr, json.size)};
        return 1;
    }

    int32_t publish(uint64_t endpoint, LibraryText json) {
        if (!valid(json)) return 0;
        std::lock_guard guard(lock_);
        const auto it = endpoints_.find(endpoint);
        if (it == endpoints_.end() || !it->second.hook) return 0;
        auto& queue = notices_[it->second.world];
        if (queue.size() >= max_notices) return 0;
        queue.push_back({endpoint, ++sequence_, std::string(json.ptr, json.size)});
        return 1;
    }

public:
    uint64_t next() { std::lock_guard guard(lock_); return ++sequence_; }
    uint64_t epoch(uint32_t world) {
        std::lock_guard guard(lock_);
        return valid_world(world) ? epochs_[world] : 0;
    }

    const char* request(uint64_t script, std::string_view caller, uint32_t world, std::string_view name,
                        uint32_t major, std::string input, uint64_t& ticket, uint64_t& epoch, uint64_t deadline) {
        if (!valid_world(world)) return "wrong_world";
        if (input.empty() || input.size() > max_bytes || caller.empty() || caller.size() > 128) return "invalid_payload";
        std::lock_guard guard(lock_);
        if (calls_.size() >= max_inflight) return "busy";
        const char* error = "unavailable";
        for (const auto& [id, entry] : endpoints_) {
            if (entry.world != world || entry.name != name) continue;
            if (entry.major != major) { error = "version_mismatch"; continue; }
            if (entry.hook) return "not_callable";
            ticket = ++sequence_;
            epoch = epochs_[world];
            calls_.emplace(ticket, Call{id, script, deadline, world, std::string(caller), std::move(input)});
            return nullptr;
        }
        return error;
    }

    void cancel(uint64_t script, uint64_t ticket) {
        std::lock_guard guard(lock_);
        auto it = calls_.find(ticket);
        if (it == calls_.end() || it->second.script != script) return;
        calls_.erase(it);
    }

    bool receive(uint64_t script, uint64_t ticket, Delivery& out) {
        std::lock_guard guard(lock_);
        const auto it = calls_.find(ticket);
        if (it == calls_.end() || it->second.script != script || !it->second.result) return false;
        out = std::move(*it->second.result);
        calls_.erase(it);
        return true;
    }

    void begin_step(uint32_t world) {
        if (!valid_world(world)) return;
        std::lock_guard guard(lock_);
        current_[world].clear();
        current_[world].swap(notices_[world]);
    }

    bool read(const Subscription& sub, size_t& index, std::string& value) {
        std::lock_guard guard(lock_);
        const auto& queue = current_[sub.world];
        while (index < queue.size()) {
            const auto& notice = queue[index++];
            if (notice.sequence <= sub.after) continue;
            const auto it = endpoints_.find(notice.endpoint);
            if (it == endpoints_.end() || it->second.major != sub.major || it->second.name != sub.name) continue;
            value = notice.value;
            return true;
        }
        return false;
    }

    LibraryApi api() {
        return {sizeof(LibraryApi), 1, this,
            [](void* p, uint32_t w) {
                try { if (p) static_cast<LibraryExchange*>(p)->reset(w); }
                catch (...) {}
            },
            [](void* p, uint32_t w) {
                try { return p ? static_cast<LibraryExchange*>(p)->epoch(w) : uint64_t{0}; }
                catch (...) { return uint64_t{0}; }
            },
            [](void* p, uint32_t w, uint64_t e, LibraryText n, uint32_t v, uint32_t h) {
                try { return p ? static_cast<LibraryExchange*>(p)->offer(w, e, n, v, h) : uint64_t{0}; }
                catch (...) { return uint64_t{0}; }
            },
            [](void* p, uint64_t id) {
                try {
                    if (!p) return;
                    auto& ex = *static_cast<LibraryExchange*>(p);
                    std::lock_guard guard(ex.lock_);
                    ex.retire_locked(id);
                } catch (...) {}
            },
            [](void* p, uint64_t id, LibraryRequest* out, char* b, uint32_t cap) {
                try { return p ? static_cast<LibraryExchange*>(p)->take(id, out, b, cap) : int32_t{0}; }
                catch (...) { return int32_t{0}; }
            },
            [](void* p, uint64_t id, uint64_t ticket, LibraryText json, int32_t failed) {
                try { return p ? static_cast<LibraryExchange*>(p)->reply(id, ticket, json, failed != 0) : int32_t{0}; }
                catch (...) { return int32_t{0}; }
            },
            [](void* p, uint64_t id, LibraryText json) {
                try { return p ? static_cast<LibraryExchange*>(p)->publish(id, json) : int32_t{0}; }
                catch (...) { return int32_t{0}; }
            }};
    }
};
}  // namespace emf::lua
