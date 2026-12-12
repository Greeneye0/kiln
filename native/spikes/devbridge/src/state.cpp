// SPDX-License-Identifier: MIT
#include "state.h"

#include "json.h"
#include "json_out.h"

namespace kiln::devbridge {

namespace {

template <class T>
std::string opt_num(const std::optional<T>& v) {
    return v ? json_number(static_cast<double>(*v)) : "null";
}

std::string text_of(const json::Value& o, const char* key) {
    const json::Value* v = o.get(key);
    return v && v->is(json::Value::Type::String) ? v->s : std::string();
}

}  // namespace

std::string state_json(const StateSnapshot& s) {
    JsonObj world;
    world.str("status", s.world_status);
    if (s.world_kind) world.str("kind", *s.world_kind);
    if (s.server_steps || s.client_steps) world.num("tick", static_cast<double>(s.server_steps ? *s.server_steps : *s.client_steps));
    if (s.generation) world.num("generation", *s.generation);
    if (s.time_of_day_h) world.num("time_of_day_h", *s.time_of_day_h);

    std::string player = "null";
    if (s.player_id) {
        JsonObj p;
        p.num("id", *s.player_id);
        if (s.position)
            p.raw("position", JsonObj().num("x", (*s.position)[0]).num("y", (*s.position)[1]).num("z", (*s.position)[2]).text());
        player = p.text();
    }

    JsonObj ticks;
    if (s.server_steps) ticks.raw("server", JsonObj().num("steps", static_cast<double>(*s.server_steps)).text());
    if (s.client_steps) ticks.raw("client", JsonObj().num("steps", static_cast<double>(*s.client_steps)).text());

    JsonObj o;
    o.str("side", s.side).raw("world", world.text());
    if (s.character) {  // EMF's shape: slot and name are null when unknown
        const CharacterSelection& c = *s.character;
        JsonObj ch;
        ch.str("storage", c.storage).raw("slot", opt_num(c.slot));
        o.raw("character", ch.raw("name", c.name ? json_quote(*c.name) : "null").text());
    } else {
        o.raw("character", JsonObj().str("storage", "unknown").text());  // Kiln has no call for it
    }
    o.raw("player", player).raw("ticks", ticks.text());
    return o.text();
}

std::string parse_mods(std::string_view text, const std::string& engine, std::vector<ModRecord>* out) {
    auto r = json::parse(text);
    if (!r.value || !r.value->is(json::Value::Type::Object)) return "not JSON";
    const json::Value* mods = r.value->get("mods");
    if (!mods || !mods->is(json::Value::Type::Array)) return "no mods list";
    for (const json::Value& m : mods->arr) {
        if (!m.is(json::Value::Type::Object)) continue;
        ModRecord rec;
        rec.id = text_of(m, "id");
        if (rec.id.empty()) continue;
        rec.name = text_of(m, "name");
        rec.version = text_of(m, "version");
        rec.status = text_of(m, engine == "emf" ? "status" : "state");
        rec.reason = text_of(m, "reason");
        rec.source = text_of(m, "source");
        rec.side = text_of(m, "side");
        rec.engine = engine;
        const json::Value* en = m.get("enabled");
        rec.enabled = en && en->is(json::Value::Type::Bool) ? en->b : rec.status != "disabled";
        out->push_back(std::move(rec));
    }
    return "ok";
}

std::string mods_json(const std::vector<ModRecord>& mods) {
    std::vector<std::string> items;
    for (const auto& m : mods) {
        JsonObj o;
        o.str("id", m.id).str("name", m.name).str("version", m.version).str("status", m.status);
        o.boolean("enabled", m.enabled).str("reason", m.reason).str("source", m.source).str("engine", m.engine);
        o.str("side", m.side);
        items.push_back(o.text());
    }
    return json_list(items);
}

}  // namespace kiln::devbridge
