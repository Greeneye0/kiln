// SPDX-License-Identifier: MIT
#pragma once
#include "services/kiln_chat_commands.h"
#include <algorithm>
#include <atomic>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>
namespace kiln::chat_commands {
inline bool name_ok(KilnStr name) {
    if (!name.ptr || !name.len || name.len > 48) return false;
    for (size_t i = 0; i < name.len; ++i) {
        const char c = name.ptr[i];
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
              c == '_' || c == '.' || c == '-' || c == ':')) return false;
    }
    return true;
}
inline bool same_name(std::string_view a, std::string_view b) {
    return a.size() == b.size() && std::equal(a.begin(), a.end(), b.begin(), [](char x, char y) {
        const auto low = [](char c) { return c >= 'A' && c <= 'Z' ? static_cast<char>(c + 32) : c; };
        return low(x) == low(y);
    });
}
inline KilnStr str(const std::string& s) { return {s.data(), s.size()}; }
struct Entry {
    KilnOwner owner;
    std::string owner_id, name, description, usage;
    uint32_t flags;
    KilnChatCommandFn fn;
    void* user;
    std::atomic<bool> live{true};
};
class Registry {
    std::mutex mu_;
    std::vector<std::shared_ptr<Entry>> entries_;
    uint64_t revision_ = 1;
public:
    KilnResult set(KilnOwner owner, std::string owner_id, const KilnChatCommandSpec* s, KilnChatCommandFn fn, void* user) {
        if (!owner || !s || s->size < sizeof *s || !name_ok(s->name) || !fn || (s->flags & ~KILN_CHAT_COMMAND_PLAYERS) ||
            (!s->description.ptr && s->description.len) || (!s->usage.ptr && s->usage.len)) return KILN_ERR_INVALID_ARGUMENT;
        auto e = std::make_shared<Entry>();
        e->owner = owner; e->owner_id = std::move(owner_id); e->name.assign(s->name.ptr, s->name.len);
        if (s->description.len) e->description.assign(s->description.ptr, s->description.len);
        if (s->usage.len) e->usage.assign(s->usage.ptr, s->usage.len);
        e->flags = s->flags; e->fn = fn; e->user = user;
        std::lock_guard lock(mu_);
        for (auto& old : entries_) if (old->owner == owner && same_name(old->name, e->name)) {
            old->live = false; old = std::move(e); ++revision_; return KILN_OK;
        }
        entries_.push_back(std::move(e)); ++revision_; return KILN_OK;
    }
    KilnResult remove(KilnOwner owner, KilnStr name) {
        if (!owner || !name_ok(name)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        auto i = std::find_if(entries_.begin(), entries_.end(), [&](auto& e) {
            return e->owner == owner && same_name(e->name, std::string_view(name.ptr, name.len));
        });
        if (i == entries_.end()) return KILN_ERR_NOT_FOUND;
        (*i)->live = false; entries_.erase(i); ++revision_; return KILN_OK;
    }
    void retire(KilnOwner owner) {
        std::lock_guard lock(mu_);
        const auto n = std::erase_if(entries_, [&](auto& e) { if (e->owner != owner) return false; e->live = false; return true; });
        if (n) ++revision_;
    }
    // Kiln.Chat polls once per server step, even when no declarations have changed.
    uint64_t revision() {
        std::lock_guard lock(mu_); return revision_;
    }
    std::vector<std::shared_ptr<Entry>> snapshot(uint64_t* revision) {
        std::lock_guard lock(mu_); *revision = revision_; return entries_;
    }
    std::shared_ptr<Entry> find(KilnOwner owner, KilnStr name) {
        std::lock_guard lock(mu_);
        for (auto& e : entries_)
            if (e->live && e->owner == owner && same_name(e->name, std::string_view(name.ptr, name.len))) return e;
        return {};
    }
    void fault(const std::shared_ptr<Entry>& entry) {
        std::lock_guard lock(mu_);
        if (entry->live.exchange(false)) { std::erase(entries_, entry); ++revision_; }
    }
};
}
