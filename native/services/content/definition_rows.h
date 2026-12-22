// SPDX-License-Identifier: MIT
// What kiln.content's item_definition_version and item_definitions (kiln_content.h, since 1.0) answer from: of each new item its
// definition's texts and the GUIDs its last build gave it, with the version at which they last changed. Kiln's item names ask it
// on any thread, a draw callback too. The definitions themselves are under store_mutex(), which a build step holds for long (a
// data pack application is one hold, a clone can take tens of milliseconds, the listing is copied under it), so a question
// never takes that lock: this table has its own, held for a lookup or an update only. It is a leaf: nothing else is taken under it.
// Writers hold store_mutex() (one exception: restamp), so the rows change in the order the definitions do.
// Header only: tests/defversion_test.cpp checks it through newcontent.cpp.
#pragma once

#include <algorithm>
#include <array>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

namespace kc::defrows {

using Guid = std::array<uint8_t, 16>;

// One item's definition as of `version`; never changed once published.
struct Row {
    uint32_t id = 0;
    uint64_t version = 0;
    bool gone = false;                         // taken out: the id is no definition any more (text is null)
    std::shared_ptr<const std::string> text;   // its JSON object without the closing brace
    std::string from;                          // the definition's "base", as it names it
    Guid base{}, icon{};                       // of its last build; zero: not built yet
};
using RowPtr = std::shared_ptr<const Row>;

class Rows {
public:
    // A definition was added or changed. text null: only something the text does not have (its owner, set aside, taken back).
    // base/icon zero (redefined, not built again yet): the last build's stay while the definition copies the same item.
    void put(const void* def, uint32_t id, std::shared_ptr<const std::string> text, const std::string& from, const Guid& base, const Guid& icon) {
        auto r = std::make_shared<Row>();
        r->id = id, r->text = std::move(text), r->from = from, r->base = base, r->icon = icon;
        std::lock_guard lock(mu_);
        auto& at = ids_[id];
        auto it = std::find_if(at.begin(), at.end(), [&](const Entry& e) { return e.def == def; });
        if (it == at.end()) it = at.insert(at.end(), Entry{def, nullptr});
        if (const RowPtr& was = it->row) {
            if (!r->text) r->text = was->text;
            if (r->base == Guid{} && was->from == from) r->base = was->base, r->icon = was->icon;
        }
        publish(it->row, std::move(r));
        if (it + 1 != at.end()) publish(at.back().row, std::make_shared<Row>(*at.back().row));  // two GUIDs with one id: the later definition answers
        if (const auto g = gone_.find(id); g != gone_.end()) order_.erase(g->second), gone_.erase(g);
    }

    // A world built the item: the GUIDs of its base item and of the icon it shows. No change, no new version.
    void built(const void* def, uint32_t id, const Guid& base, const Guid& icon) {
        std::lock_guard lock(mu_);
        const auto at = ids_.find(id);
        if (at == ids_.end()) return;
        for (Entry& e : at->second)
            if (e.def == def && (e.row->base != base || e.row->icon != icon)) {
                auto r = std::make_shared<Row>(*e.row);
                r->base = base, r->icon = icon;
                publish(e.row, std::move(r));
                if (&e != &at->second.back()) publish(at->second.back().row, std::make_shared<Row>(*at->second.back().row));  // as in put()
            }
    }

    // Something a reader is told beside the row changed (the item's root base, shown_self.h): a new version of the item.
    void restamp(uint32_t id) {
        std::lock_guard lock(mu_);
        if (const auto at = ids_.find(id); at != ids_.end()) publish(at->second.back().row, std::make_shared<Row>(*at->second.back().row));
    }

    // The definition was taken out.
    void remove(const void* def, uint32_t id) {
        std::lock_guard lock(mu_);
        const auto at = ids_.find(id);
        if (at == ids_.end()) return;
        const auto it = std::find_if(at->second.begin(), at->second.end(), [&](const Entry& e) { return e.def == def; });
        if (it == at->second.end()) return;
        order_.erase(it->row->version);
        at->second.erase(it);
        if (!at->second.empty()) {
            publish(at->second.back().row, std::make_shared<Row>(*at->second.back().row));
            return;
        }
        ids_.erase(at);
        auto r = std::make_shared<Row>();
        r->id = id, r->gone = true;
        RowPtr none;
        publish(none, std::move(r));
        gone_[id] = version_;
    }

    // A change of a definition that is no item (a recipe): the version of all.
    void other() {
        std::lock_guard lock(mu_);
        ++version_;
    }

    // The newest version of all (id 0), or the item's; false: no definition has the id.
    bool version(uint32_t id, uint64_t* out) const {
        std::lock_guard lock(mu_);
        if (!id) return *out = version_, true;
        const auto at = ids_.find(id);
        return at != ids_.end() && (*out = at->second.back().row->version, true);
    }

    // The rows newer than `since`, oldest change first: every item's (id 0; those taken out too), or the item's own. *now: the
    // version they bring a reader to. false: no definition has the id.
    bool changed(uint32_t id, uint64_t since, std::vector<RowPtr>* out, uint64_t* now) const {
        std::lock_guard lock(mu_);
        if (!id) {
            *now = version_;
            for (auto it = order_.upper_bound(since); it != order_.end(); ++it) out->push_back(it->second);
            return true;
        }
        const auto at = ids_.find(id);
        if (at == ids_.end()) return false;
        const RowPtr& r = at->second.back().row;
        *now = r->version;
        if (r->version > since) out->push_back(r);
        return true;
    }

private:
    struct Entry {
        const void* def;
        RowPtr row;
    };
    void publish(RowPtr& slot, std::shared_ptr<Row> next) {  // mu_ held
        if (slot) order_.erase(slot->version);
        next->version = ++version_;
        slot = std::move(next);
        order_.emplace(slot->version, slot);
    }

    mutable std::mutex mu_;
    uint64_t version_ = 1;
    std::unordered_map<uint32_t, std::vector<Entry>> ids_;  // an id's definitions, oldest first (two GUIDs may hash alike)
    std::map<uint64_t, RowPtr> order_;                      // the current rows by version
    std::unordered_map<uint32_t, uint64_t> gone_;           // ids taken out: their row in order_
};

}  // namespace kc::defrows
