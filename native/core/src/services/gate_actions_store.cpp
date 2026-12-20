// SPDX-License-Identifier: MIT
// The Gate's actions framework, in-core: the catalog, receipts, counts and the recent ring (gate_actions_store.h).
// gate: binder core (no game memory: the actions' binders touch it)
#include "gate_actions_store.h"
#include "gate_core.h"

#include <algorithm>
#include <cstdio>
#include <cstring>

namespace kiln::gate {
namespace {

using actions::sv;

std::string jesc(std::string_view s) {
    std::string o;
    o.reserve(s.size() + 2);
    o += '"';
    for (unsigned char c : s) {
        switch (c) {
            case '"': o += "\\\""; break;
            case '\\': o += "\\\\"; break;
            case '\n': o += "\\n"; break;
            case '\r': o += "\\r"; break;
            case '\t': o += "\\t"; break;
            default:
                if (c < 0x20) {
                    char b[8];
                    std::snprintf(b, sizeof b, "\\u%04x", c);
                    o += b;
                } else {
                    o += static_cast<char>(c);
                }
        }
    }
    o += '"';
    return o;
}

// a JSON object text as it is when it parses, else as a string (records keep what a binder said)
std::string jobj(std::string_view s) {
    if (s.empty()) return "{}";
    const auto j = nlohmann::json::parse(s.begin(), s.end(), nullptr, false);
    return !j.is_discarded() && j.is_object() ? j.dump() : jesc(s);
}

std::string cut(std::string_view s, size_t n) { return std::string(s.substr(0, std::min(n, s.size()))); }

KilnResult copy_out(const std::string& text, char* buf, size_t cap, size_t* out_len) {
    if (!buf && cap) return KILN_ERR_INVALID_ARGUMENT;
    if (out_len) *out_len = text.size();
    if (!cap) return KILN_ERR_BUFFER_TOO_SMALL;
    const size_t n = std::min(text.size(), cap - 1);
    std::memcpy(buf, text.data(), n);
    buf[n] = '\0';
    return n == text.size() ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

const char* key_name(uint32_t k) {
    switch (k) {
        case KILN_GATE_KEY_ENTITY: return "entity";
        case KILN_GATE_KEY_CHARACTER: return "character";
        case KILN_GATE_KEY_ITEM: return "item";
        case KILN_GATE_KEY_HOLDER: return "holder";
        case KILN_GATE_KEY_WORLD: return "world";
        case KILN_GATE_KEY_PET: return "pet";
        case KILN_GATE_KEY_ID: return "id";
        case KILN_GATE_KEY_EVENT: return "event";
        case KILN_GATE_KEY_RAW: return "raw";
        case KILN_GATE_KEY_ASSET: return "asset";
        default: return "none";
    }
}
const char* world_name(uint32_t w) { return w == KILN_WORLD_CLIENT ? "client" : w == KILN_WORLD_PREDICTION ? "prediction" : "server"; }
const char* outcome_name(uint32_t o) {
    static const char* const n[] = {"queued", "applied", "clamped", "refused", "dropped", "pending", "uncertain"};
    return o < 7 ? n[o] : "?";
}

// an action's state on this build, as registries say it (a call of one that is not proven is refused with its reason)
const char* state_name(uint32_t m) {
    switch (m) {
        case KILN_REGISTRY_MAPPED: return "proven";
        case KILN_REGISTRY_UNMAPPED: return "unmapped";
        case KILN_REGISTRY_UNPROVEN: return "unproven";
        case KILN_REGISTRY_REMOVED: return "removed";
        default: return "unknown";
    }
}

bool is_name(std::string_view s) {
    if (s.empty() || s.size() > 64 || s[0] < 'a' || s[0] > 'z') return false;
    for (char c : s)
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
    return true;
}

}  // namespace

ActionStore::Entry* ActionStore::by_field_locked(uint32_t field) {
    for (auto it = entries_.rbegin(); it != entries_.rend(); ++it)
        if ((*it)->live && (*it)->field == field && alive_locked(**it)) return it->get();
    return nullptr;
}
ActionStore::Entry* ActionStore::by_name_locked(std::string_view name) {
    for (auto it = entries_.rbegin(); it != entries_.rend(); ++it)
        if ((*it)->live && (*it)->full == name && alive_locked(**it)) return it->get();
    return nullptr;
}
// a kind that went away (its service revoked, unregistered) takes its actions with it: its field handle names
// nothing, or another field now
bool ActionStore::alive_locked(const Entry& e) {
    if (!env_.field_by_name) return true;
    return env_.field_by_name(env_.user, e.registry, e.name) == e.field;
}

std::string ActionStore::key_text(const Entry* e, const KilnGateKey& k) {
    const uint32_t kind = k.kind ? k.kind : e ? e->key_kind : 0;
    char b[64];
    switch (kind) {
        case KILN_GATE_KEY_ENTITY:
            if (k.b) std::snprintf(b, sizeof b, "e:%llu.%llu", (unsigned long long)k.a, (unsigned long long)k.b);
            else std::snprintf(b, sizeof b, "e:%llu", (unsigned long long)k.a);
            return b;
        case KILN_GATE_KEY_CHARACTER:
            std::snprintf(b, sizeof b, "c:%016llx.%llu", (unsigned long long)k.a, (unsigned long long)k.b);
            return b;
        case KILN_GATE_KEY_ITEM:
            if (k.b) std::snprintf(b, sizeof b, "ie:%llu.%llu", (unsigned long long)k.a, (unsigned long long)k.b);
            else std::snprintf(b, sizeof b, "i:%016llx", (unsigned long long)k.a);
            return b;
        case KILN_GATE_KEY_WORLD: return "world";
        case KILN_GATE_KEY_PET:
            std::snprintf(b, sizeof b, "pet:%llu", (unsigned long long)k.a);
            return b;
        default:
            std::snprintf(b, sizeof b, "%s:%llu.%llu", key_name(kind), (unsigned long long)k.a, (unsigned long long)k.b);
            return b;
    }
}

KilnResult ActionStore::register_actions(KilnOwner service, const KilnGateKindDesc* kind, uint32_t first_field,
                                         const KilnGateActionDesc* actions, uint32_t count) {
    if (!service || !kind || kind->size < sizeof(KilnGateKindDesc) || !first_field || (count && !actions) || count > 1024 ||
        !kind->fields)
        return KILN_ERR_INVALID_ARGUMENT;
    const std::string registry(sv(kind->registry));
    std::vector<std::unique_ptr<Entry>> fresh;
    for (uint32_t i = 0; i < count; ++i) {
        const KilnGateActionDesc& d = actions[i];
        const std::string name(sv(d.name));
        auto refuse = [&](const std::string& why) {
            log(KILN_LOG_ERROR, "gate: actions of " + registry + ": " + (name.empty() ? std::string("#") + std::to_string(i) : name) +
                                    ": " + why + " (no action of this registry is offered)");
            return KILN_ERR_INVALID_ARGUMENT;
        };
        if (d.size < sizeof(KilnGateActionDesc)) return refuse("descriptor of another build");
        if (!is_name(name)) return refuse("not a Kiln name");
        if (d.field >= kind->field_count) return refuse("its field index is past the kind's fields");
        if (!(kind->fields[d.field].flags & KILN_GATE_F_ACTION)) return refuse("its field is not a KILN_GATE_F_ACTION field");
        if (sv(kind->fields[d.field].name) != name) return refuse("its field is named " + std::string(sv(kind->fields[d.field].name)));
        if (d.arg_count && !d.args) return refuse("no arguments array");
        auto e = std::make_unique<Entry>();
        e->registry = registry;
        e->name = name;
        e->full = registry + "." + name;
        e->doc.assign(sv(d.doc));
        e->receipt.assign(sv(d.receipt));
        e->field = first_field + d.field;
        e->key_kind = kind->key_kind;
        e->side = kind->side;
        e->world_kind = kind->world_kind;
        e->flags = d.flags;
        e->mapping = kind->fields[d.field].mapping;
        e->why.assign(sv(kind->fields[d.field].reason));
        e->service = service;
        for (uint32_t a = 0; a < d.arg_count; ++a) {
            const KilnGateActionArg& s = d.args[a];
            if (!is_name(sv(s.name))) return refuse("argument #" + std::to_string(a) + " is not a Kiln name");
            if (s.type < KILN_GATE_ARG_NUMBER || s.type > KILN_GATE_ARG_JSON) return refuse("argument " + std::string(sv(s.name)) + " has no known type");
            if (s.type == KILN_GATE_ARG_ENUM && !s.values.len) return refuse("enum argument " + std::string(sv(s.name)) + " has no values");
            Arg arg;
            arg.name.assign(sv(s.name));
            arg.values.assign(sv(s.values));
            arg.doc.assign(sv(s.doc));
            arg.type = s.type, arg.flags = s.flags, arg.min = s.min, arg.max = s.max;
            e->args.push_back(std::move(arg));
        }
        for (const Arg& a : e->args)
            e->view.push_back(KilnGateActionArg{actions::ks(a.name), a.type, a.flags, a.min, a.max, actions::ks(a.values), actions::ks(a.doc)});
        fresh.push_back(std::move(e));
    }
    std::lock_guard l(mu_);
    for (auto& e : entries_)
        if (e->registry == registry) e->live = false;  // a later call for the same registry replaces its actions
    for (auto& e : fresh) entries_.push_back(std::move(e));
    return KILN_OK;
}

// Table::complete records its answer here, then hands it to the Gate. Until the Gate has taken it the answer is private:
// the Gate alone decides whether it came in time (ActionDecision), so a report, a lost completion or this store's clock
// never ends a call. Settled lazily, at the next read or record; no timer. False: the Gate still waits.
bool ActionStore::settle_open_locked(uint64_t ticket, bool evict) {
    auto it = open_.find(ticket);
    if (it == open_.end()) return true;
    Open& o = it->second;
    ActionDecision d = o.gate ? o.gate->load(std::memory_order_acquire) : ActionDecision{o.answer, true};
    if (d.outcome == KILN_GATE_PENDING) {
        if (!evict) return false;
        d = {KILN_GATE_UNCERTAIN, false};
    }
    const bool answered = d.answered && d.outcome == o.answer;
    if (o.recorded) {
        Count& c = counts_.at({o.action, o.who});
        if (c.pending) --c.pending;
        if (d.outcome == KILN_GATE_REFUSED || d.outcome == KILN_GATE_DROPPED) ++c.refused;
        if (answered) c.last_step = std::max(c.last_step, o.step);
        // its row, unless 256 later calls rolled it out of the recent ring
        if (const uint64_t age = next_recent_ - o.recent; age <= recent_.size()) {
            Recent& row = recent_[recent_.size() - age];
            row.outcome = d.outcome;
            if (answered) {
                row.reason = o.reason, row.receipt = o.receipt;
            } else if (d.outcome == KILN_GATE_UNCERTAIN) {
                row.reason = "gate:no_binder: the pending action expired";
            }
        }
    }
    if (answered && !o.receipt.empty()) keep_receipt_locked(ticket, std::move(o.receipt), o.at_us);
    open_.erase(it);
    return true;
}

void ActionStore::prune_open_locked(bool adding) {
    // Settled calls go from both ends: a long hold at the front keeps none of the newer ones. The middle is swept for a
    // report, and at the bound only when an answer came since the last sweep (else only what the Gate expired behind a newer
    // ticket could go: it expires the oldest tickets first).
    while (!open_order_.empty() && settle_open_locked(open_order_.front())) open_order_.pop_front();
    while (!open_order_.empty() && settle_open_locked(open_order_.back())) open_order_.pop_back();
    if (!adding || (open_order_.size() >= kReceipts && answers_)) {
        std::erase_if(open_order_, [this](uint64_t t) { return settle_open_locked(t); });
        answers_ = 0;
    }
    if (adding && open_order_.size() >= kReceipts) {
        settle_open_locked(open_order_.front(), true);
        open_order_.pop_front();
    }
}

KilnResult ActionStore::record(const KilnGateActionRecord* r) {
    // 128 bytes: a record without elapsed_ns (before the review of G10)
    if (!r || r->size < offsetof(KilnGateActionRecord, elapsed_ns) || !r->field) return KILN_ERR_INVALID_ARGUMENT;
    const bool pending = r->ticket && r->outcome == KILN_GATE_PENDING;
    const bool completion = (r->flags & KILN_GATE_ACTION_COMPLETION) != 0;
    if (completion && (!r->ticket || pending || r->outcome == KILN_GATE_QUEUED || r->outcome > KILN_GATE_UNCERTAIN))
        return KILN_ERR_INVALID_ARGUMENT;
    // Asked before this store's lock. Null: the Gate has ended this ticket already, so nothing answers it any more.
    ActionOutcome gate;
    if ((pending || completion) && env_.watch_action && !(gate = env_.watch_action(env_.user, r->ticket))) return KILN_ERR_NOT_FOUND;
    const std::string who = r->owner && env_.owner_label ? env_.owner_label(env_.user, r->owner) : std::string();
    std::lock_guard l(mu_);
    const Entry* e = by_field_locked(r->field);
    const std::string action = e ? e->full : "#" + std::to_string(r->field);
    const bool noted = (r->flags & KILN_GATE_ACTION_NOTED) != 0;
    const std::string asker = who.empty() ? std::string("?") : who;
    if (pending || completion) {
        auto it = open_.find(r->ticket);
        if (it == open_.end()) {
            // A completion first: its handler, or another thread, answered before dispatch recorded the call. The Gate
            // keeps such an answer until it has published the ticket; so does this. Without the Gate: a forgotten ticket.
            if (completion && !gate) return KILN_ERR_NOT_FOUND;
            prune_open_locked(true);
            it = open_.try_emplace(r->ticket).first;
            it->second.gate = std::move(gate);
            open_order_.push_back(r->ticket);
        } else if (pending && it->second.recorded) {
            return KILN_ERR_INVALID_ARGUMENT;
        }
        if (pending) {
            Open& o = it->second;
            o.action = action, o.who = asker, o.recent = next_recent_, o.recorded = true;
        }
    }
    if (r->ticket && !pending) {
        if (auto it = open_.find(r->ticket); it != open_.end()) {
            Open& o = it->second;
            if (completion || o.recorded) {  // the answer of the call: not another one
                if (o.answer != KILN_GATE_PENDING) return KILN_GATE_ACTION_ERR_ANSWERED;  // the first answer stands
                o.answer = r->outcome, o.step = r->step, o.at_us = now();
                o.reason = cut(sv(r->reason), 160), o.receipt = cut(sv(r->receipt), actions::kMaxReceipt);
                ++answers_;
                return KILN_OK;
            }
            open_.erase(it);  // the handler completed the call, then answered it at once after all: the Gate takes that one
        }
    }
    Count& c = counts_[{action, asker}];
    // the handler's time inside the Gate's turn (records of 136 bytes): one past the turn's whole budget is named once
    const uint64_t elapsed_us = r->size >= offsetof(KilnGateActionRecord, elapsed_ns) + sizeof r->elapsed_ns ? r->elapsed_ns / 1000 : 0;
    std::string slow_line;
    if (elapsed_us > c.max_us) c.max_us = elapsed_us;
    if (elapsed_us > kSlowUs) {
        ++c.slow;
        if (!c.told) {
            c.told = true;
            char ms[32];
            std::snprintf(ms, sizeof ms, "%.1f", static_cast<double>(elapsed_us) / 1000.0);
            slow_line = "gate: action " + action + " of " + asker + " ran " + ms +
                        " ms inside the Gate's turn (its budget is 1.0 ms for every write and action of the step): its handler "
                        "must not search, load or wait there; it answers PENDING and finishes later (Table::complete)";
        }
    }
    ++c.calls;
    if (noted) ++c.noted;
    if (r->outcome == KILN_GATE_REFUSED || r->outcome == KILN_GATE_DROPPED) ++c.refused;
    if (r->outcome == KILN_GATE_PENDING) ++c.pending;
    Recent x;
    x.ticket = r->ticket, x.step = r->step, x.outcome = r->outcome, x.noted = noted;
    x.action = action, x.who = who, x.key = key_text(e, r->key);
    x.args = cut(sv(r->arguments), 512), x.receipt = cut(sv(r->receipt), actions::kMaxReceipt), x.reason = cut(sv(r->reason), 160);
    x.source = cut(sv(r->source), 160);
    recent_.push_back(std::move(x));
    ++next_recent_;
    if (recent_.size() > kRecent) recent_.pop_front();
    c.last_step = std::max(c.last_step, r->step);
    if (r->ticket && r->receipt.len && !pending) keep_receipt_locked(r->ticket, cut(sv(r->receipt), actions::kMaxReceipt), now());
    if (!slow_line.empty()) log(KILN_LOG_WARN, slow_line);  // a leaf: the core's log takes no Gate lock
    return KILN_OK;
}

void ActionStore::keep_receipt_locked(uint64_t ticket, std::string json, uint64_t t) {
    auto [it, fresh] = receipts_.try_emplace(ticket);
    it->second = {std::move(json), t};
    if (fresh) receipt_order_.push_back(ticket);
    while (!receipt_order_.empty()) {
        auto first = receipts_.find(receipt_order_.front());
        if (first != receipts_.end()) {
            if (receipt_order_.size() <= kReceipts && (t <= kKeepUs || first->second.at_us >= t - kKeepUs)) break;
            receipts_.erase(first);
        }
        receipt_order_.pop_front();
    }
}

KilnResult ActionStore::catalog_json(char* buf, size_t cap, size_t* out_len) {
    if (!buf && cap) return KILN_ERR_INVALID_ARGUMENT;
    std::string j = "[";
    {
        std::lock_guard l(mu_);
        bool first = true;
        for (const auto& p : entries_) {
            const Entry& e = *p;
            if (!e.live || !alive_locked(e)) continue;
            if (!first) j += ',';
            first = false;
            j += "{\"action\":" + jesc(e.full) + ",\"ref\":" + jesc(e.registry + "[<" + key_name(e.key_kind) + ">]." + e.name) +
                 ",\"field\":" + std::to_string(e.field) + ",\"key\":\"" + key_name(e.key_kind) + "\",\"side\":\"" +
                 (e.side == KILN_SIDE_CLIENT || (e.flags & KILN_GATE_ACTION_F_CLIENT) ? "client" : "server") +
                 "\",\"world\":\"" + world_name(e.world_kind) + "\",\"pending\":" +
                 ((e.flags & KILN_GATE_ACTION_F_PENDING) ? "true" : "false") + ",\"receipt\":" + jobj(e.receipt) +
                 ",\"state\":\"" + state_name(e.mapping) + "\"" +
                 (e.mapping != KILN_REGISTRY_MAPPED && !e.why.empty() ? ",\"reason\":" + jesc(e.why) : std::string()) +
                 ",\"arguments\":{";
            bool fa = true;
            for (const Arg& a : e.args) {
                if (!fa) j += ',';
                fa = false;
                j += jesc(a.name) + ":{\"type\":\"" + actions::arg_type_name(a.type) + "\",\"required\":" +
                     ((a.flags & KILN_GATE_ARG_REQUIRED) ? "true" : "false");
                if (a.min <= a.max) {
                    char b[96];
                    std::snprintf(b, sizeof b, ",\"min\":%.17g,\"max\":%.17g", a.min, a.max);
                    j += b;
                }
                if (!a.values.empty()) {
                    j += ",\"values\":[";
                    size_t at = 0;
                    bool fv = true;
                    while (at <= a.values.size()) {
                        const size_t comma = a.values.find(',', at);
                        if (!fv) j += ',';
                        fv = false;
                        j += jesc(a.values.substr(at, comma == std::string::npos ? std::string::npos : comma - at));
                        if (comma == std::string::npos) break;
                        at = comma + 1;
                    }
                    j += ']';
                }
                if (!a.doc.empty()) j += ",\"doc\":" + jesc(a.doc);
                j += '}';
            }
            j += "},\"doc\":" + jesc(e.doc) + "}";
        }
    }
    j += "]";
    return copy_out(j, buf, cap, out_len);
}

KilnResult ActionStore::find(KilnStr name, uint32_t field, KilnGateActionInfo* out) {
    if (!out || out->size < sizeof(KilnGateActionInfo) || (!name.len && !field)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard l(mu_);
    const Entry* e = name.len ? by_name_locked(sv(name)) : by_field_locked(field);
    if (!e) return KILN_ERR_NOT_FOUND;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->field = e->field;
    out->key_kind = e->key_kind;
    out->side = (e->flags & KILN_GATE_ACTION_F_CLIENT) ? static_cast<uint32_t>(KILN_SIDE_CLIENT) : e->side;
    out->world_kind = e->world_kind;
    out->flags = e->flags;
    out->arg_count = static_cast<uint32_t>(e->view.size());
    out->registry = actions::ks(e->registry);
    out->name = actions::ks(e->name);
    out->doc = actions::ks(e->doc);
    out->receipt = actions::ks(e->receipt);
    out->args = e->view.empty() ? nullptr : e->view.data();
    return KILN_OK;
}

KilnResult ActionStore::receipt_json(uint64_t ticket, char* buf, size_t cap, size_t* out_len) {
    if (!ticket || (!buf && cap)) return KILN_ERR_INVALID_ARGUMENT;
    std::string text;
    {
        std::lock_guard l(mu_);
        if (!settle_open_locked(ticket)) return KILN_ERR_NOT_FOUND;
        auto it = receipts_.find(ticket);
        if (it == receipts_.end()) return KILN_ERR_NOT_FOUND;
        const uint64_t t = now();
        if (t > kKeepUs && it->second.at_us < t - kKeepUs) return KILN_ERR_NOT_FOUND;
        text = it->second.json;
    }
    return copy_out(text, buf, cap, out_len);
}

KilnResult ActionStore::records_json(char* buf, size_t cap, size_t* out_len) {
    if (!buf && cap) return KILN_ERR_INVALID_ARGUMENT;
    std::string j = "{\"actions\":[";
    {
        std::lock_guard l(mu_);
        prune_open_locked(false);
        bool first = true;
        for (const auto& [k, c] : counts_) {
            if (!first) j += ',';
            first = false;
            j += "{\"action\":" + jesc(k.first) + ",\"who\":" + jesc(k.second) + ",\"calls\":" + std::to_string(c.calls) +
                 ",\"noted\":" + std::to_string(c.noted) + ",\"refused\":" + std::to_string(c.refused) +
                 ",\"pending\":" + std::to_string(c.pending) + ",\"lastStep\":" + std::to_string(c.last_step) +
                 ",\"slow\":" + std::to_string(c.slow) + ",\"maxUs\":" + std::to_string(c.max_us) + "}";
        }
        j += "],\"recent\":[";
        first = true;
        for (const Recent& r : recent_) {
            if (!first) j += ',';
            first = false;
            j += "{\"ticket\":" + std::to_string(r.ticket) + ",\"action\":" + jesc(r.action) + ",\"key\":" + jesc(r.key) +
                 ",\"who\":" + jesc(r.who) + ",\"outcome\":\"" + outcome_name(r.outcome) + "\",\"arguments\":" + jobj(r.args) +
                 ",\"receipt\":" + jobj(r.receipt) + ",\"reason\":" + jesc(r.reason) + ",\"step\":" + std::to_string(r.step) +
                 ",\"noted\":" + (r.noted ? "true" : "false") + ",\"source\":" + jesc(r.source) + "}";
        }
        j += "]}";
    }
    return copy_out(j, buf, cap, out_len);
}

size_t ActionStore::catalog_size() {
    std::lock_guard l(mu_);
    size_t n = 0;
    for (const auto& e : entries_) n += e->live && alive_locked(*e);
    return n;
}

}  // namespace kiln::gate
