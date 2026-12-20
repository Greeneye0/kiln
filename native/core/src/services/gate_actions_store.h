// SPDX-License-Identifier: MIT
// The Gate's actions framework, in-core (lane G10): the catalog of every registered binder's actions, the receipts by
// ticket, the per (action, mod) counts and the recent ring (kiln.gate.actions, abi/services/kiln_gate_actions.h;
// kiln.internal.gate.actions, ../gate_actions.h). No game memory here: binders run the actions.
// gate: binder core (no game memory: the actions' binders touch it)
#pragma once
#include <cstdint>
#include <deque>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "../gate_actions.h"

namespace kiln::gate {

struct ActionsEnv {
    void* user = nullptr;
    // what reports print for an owner ("bigstacks", "emf:big_stacks"); "" when unknown
    std::string (*owner_label)(void* user, KilnOwner owner) = nullptr;
    // the field handle of registry.field now (0: gone): a catalog row whose kind went away is left out
    uint32_t (*field_by_name)(void* user, std::string_view registry, std::string_view field) = nullptr;
    uint64_t (*now_us)(void* user) = nullptr;
    void (*log)(void* user, int level, const char* text) = nullptr;
};

class ActionStore {
public:
    static constexpr size_t kRecent = 256;          // the recent ring
    static constexpr size_t kReceipts = 16384;      // receipts kept (oldest first)
    static constexpr uint64_t kKeepUs = 600000000;  // 10 minutes, as the Gate's results
    static constexpr uint64_t kSlowUs = 1000;       // a handler past the server turn's whole budget (1.0 ms) is slow

    explicit ActionStore(const ActionsEnv& env) : env_(env) {}

    // kiln.internal.gate.actions
    KilnResult register_actions(KilnOwner service, const KilnGateKindDesc* kind, uint32_t first_field,
                                const KilnGateActionDesc* actions, uint32_t count);
    KilnResult record(const KilnGateActionRecord* r);

    // kiln.gate.actions
    KilnResult catalog_json(char* buf, size_t cap, size_t* out_len);
    KilnResult find(KilnStr name, uint32_t field, KilnGateActionInfo* out);
    KilnResult receipt_json(uint64_t ticket, char* buf, size_t cap, size_t* out_len);
    KilnResult records_json(char* buf, size_t cap, size_t* out_len);

    // tests
    size_t catalog_size();

private:
    struct Arg {
        std::string name, values, doc;
        uint32_t type = 0, flags = 0;
        double min = 1, max = 0;
    };
    struct Entry {  // one action (stable storage: find()'s strings point here while it is registered)
        std::string registry, name, doc, receipt, full;  // full: "creatureState.damage"
        uint32_t field = 0, key_kind = 0, side = 0, world_kind = 0, flags = 0;
        uint32_t mapping = 0;     // its field's KILN_REGISTRY_MAPPED .. REMOVED as registered (not MAPPED: calls are refused)
        std::string why;          // its field's reason when not mapped
        KilnOwner service = 0;
        std::vector<Arg> args;
        std::vector<KilnGateActionArg> view;  // args as KilnGateActionArg (pointing into args)
        bool live = true;
    };
    struct Count {
        uint64_t calls = 0, noted = 0, refused = 0, pending = 0, last_step = 0;
        uint64_t slow = 0, max_us = 0;  // handlers that ran longer than the turn's budget; the longest run (microseconds)
        bool told = false;              // kiln.log named it (once per action and mod)
    };
    struct Recent {
        uint64_t ticket = 0, step = 0;
        std::string action, key, who, args, receipt, reason, source;
        uint32_t outcome = 0;
        bool noted = false;
    };
    struct Receipt {
        std::string json;
        uint64_t at_us = 0;
    };
    struct Open {  // a PENDING call waiting for its answer (Table::complete): whose counts the answer settles
        std::string action, who;
        uint64_t at_us = 0;
    };

    void prune_open_locked(uint64_t now_us, bool adding);
    Entry* by_field_locked(uint32_t field);
    Entry* by_name_locked(std::string_view name);
    bool alive_locked(const Entry& e);
    std::string key_text(const Entry* e, const KilnGateKey& k);
    void log(int level, const std::string& text) {
        if (env_.log) env_.log(env_.user, level, text.c_str());
    }
    uint64_t now() { return env_.now_us ? env_.now_us(env_.user) : 0; }

    ActionsEnv env_;
    std::mutex mu_;
    std::deque<std::unique_ptr<Entry>> entries_;           // never freed: find()'s pointers stay valid
    std::map<std::pair<std::string, std::string>, Count> counts_;  // (action, who)
    std::deque<Recent> recent_;
    std::unordered_map<uint64_t, Receipt> receipts_;
    std::deque<uint64_t> receipt_order_;
    std::unordered_map<uint64_t, Open> open_;  // PENDING calls by ticket (as long as receipts are kept, at most kReceipts)
    std::deque<uint64_t> open_order_;
};

}  // namespace kiln::gate
