// SPDX-License-Identifier: MIT
#include <windows.h>
#include <doctest.h>
#include <string>
#include "lua_host/host.h"
#include "lua_host/library_exchange.h"
using emf::lua::Host;
#include "lua_test_fake.h"

namespace {
emf::lua::LibraryText text_of(std::string_view s) { return {s.data(), s.size()}; }
uint64_t offer(const emf::lua::LibraryApi* b, std::string_view name, bool hook = false, uint32_t side = 0) {
    return b->offer(b->self, side, b->epoch(b->self, side), text_of(name), 1, hook);
}
}

TEST_CASE("Lua libraries: request, caller identity, precise JSON and one-shot replies on the correct world") {
    Rig r(L"library_call");
    add_script(r.dir, "shop", R"LUA(
local sent = false
emf.on_tick(function(w)
  if sent then return end
  sent = true
  local lib = emf.libraries
  local function bad() error('unexpected reply') end
  assert(select(2,lib.call(w,'missing:get',1,1,bad))=='unavailable')
  assert(select(2,lib.call(w,'market:api.quote',2,1,bad))=='version_mismatch')
  assert(select(2,lib.call(w,'market:api.quote',1,string.rep('x',16385),bad))=='invalid_payload')
  assert(lib.call(w, 'market:api.quote', 1, {amount=100}, function(world,reply,err)
    assert(not err and reply.price==85 and reply.order==9007199254740993)
    emf.log('quote returned')
  end))
end)
)LUA");
    Host h(&r.api, r.dir);
    h.load_all();
    auto b = h.library_api();
    const auto id = offer(b, "market:api.quote");
    REQUIRE(id != 0);
    CHECK(offer(b, "market:api.quote") == 0);
    h.tick(kServer);
    emf::lua::LibraryRequest q{};
    char data[256]{};
    REQUIRE(b->take(b->self, id, &q, data, sizeof data) == 1);
    CHECK(std::string(data, q.caller_size) == "shop");
    CHECK(std::string(data + q.caller_size, q.payload_size) == R"({"amount":100})");
    const auto answer = text_of(R"({"price":85,"order":9007199254740993})");
    CHECK(b->reply(b->self, id + 1, q.ticket, answer, 0) == 0);
    CHECK(b->reply(b->self, id, q.ticket, answer, 0) == 1);
    CHECK(b->reply(b->self, id, q.ticket, answer, 0) == 0);
    h.tick(kClient);
    CHECK_FALSE(logged("quote returned"));
    h.tick(kServer);
    CHECK(logged("quote returned"));
    CHECK(h.status("shop") == "running");
}

TEST_CASE("Lua libraries: hooks are versioned, scoped and removable from a callback") {
    Rig r(L"library_events");
    add_script(r.dir,"ledger",R"LUA(
local lib=emf.libraries
local token
local count=0
token=assert(lib.subscribe('market:quoted',1,function(w,v)
  count=count+1
  assert(count==1 and v.amount==85)
  assert(lib.unsubscribe(token) and not lib.unsubscribe(token))
  emf.log('ledger received')
end))
assert(lib.subscribe('market:quoted',2,function() error('wrong major') end))
assert(lib.subscribe('market:quoted',1,function() error('wrong side') end,'client'))
)LUA");
    Host h(&r.api,r.dir);
    auto b=h.library_api();
    const auto hook=offer(b,"market:quoted",true);
    CHECK(b->publish(b->self,hook,text_of("0")) == 1);
    h.load_all();
    CHECK(b->publish(b->self,hook,text_of(R"({"amount":85})")) == 1);
    CHECK(b->publish(b->self,hook,text_of("2")) == 1);
    h.tick(kClient);
    CHECK_FALSE(logged("ledger received"));
    h.tick(kServer);
    CHECK(logged("ledger received"));
    CHECK(h.status("ledger") == "running");
    b->retire(b->self,hook);
    CHECK(b->publish(b->self,hook,text_of("3")) == 0);
}

TEST_CASE("Lua libraries: retirement refuses pending requests and a world change drops both directions") {
    Rig r(L"library_close");
    add_script(r.dir,"consumer",R"LUA(
local count=0
emf.libraries.subscribe('market:event',1,function() error('stale event') end)
emf.on_tick(function(w)
  count=count+1
  if count > 2 then return end
  assert(emf.libraries.call(w,'market:query',1,'sample',function(world,value,err)
    assert(count==1 and value==nil and err=='provider_unloaded')
    emf.log('retired')
  end))
end)
)LUA");
    Host h(&r.api,r.dir);
    h.load_all();
    auto b=h.library_api();
    auto id=offer(b,"market:query");
    h.tick(kServer);
    b->retire(b->self,id);
    id=offer(b,"market:query");
    h.tick(kServer);
    CHECK(logged("retired"));
    auto hook=offer(b,"market:event",true);
    CHECK(b->publish(b->self,hook,text_of("3"))==1);
    b->reset(b->self,0);
    h.tick(kServer);
    CHECK(h.status("consumer")=="running");
    char data[256]{};
    emf::lua::LibraryRequest q{};
    CHECK(b->take(b->self,id,&q,data,sizeof data)==0);
}

TEST_CASE("Lua libraries: a timed-out operation never starts and a reset releases pending capacity") {
    using Exchange = emf::lua::LibraryExchange;
    Exchange exchange;
    auto api = exchange.api();
    auto id = offer(&api, "market:api.sell");
    uint64_t ticket = 0, epoch = 0;
    REQUIRE(exchange.request(1, "shop", 0, "market:api.sell", 1, "1", ticket, epoch, 0) == nullptr);
    char bytes[64]{};
    emf::lua::LibraryRequest request{};
    CHECK(api.take(api.self, id, &request, bytes, sizeof bytes) == 0);
    Exchange::Delivery reply{};
    REQUIRE(exchange.receive(1, ticket, reply));
    CHECK(std::string_view(reply.error) == "timeout");
    REQUIRE(exchange.request(1, "shop", 0, "market:api.sell", 1, "2", ticket, epoch, UINT64_MAX) == nullptr);
    api.reset(api.self, 0);
    CHECK_FALSE(exchange.receive(1, ticket, reply));
    CHECK(api.take(api.self, id, &request, bytes, sizeof bytes) == 0);
}

TEST_CASE("Lua libraries: retirement keeps completed replies and frees dead notice queue capacity") {
    using Exchange = emf::lua::LibraryExchange;
    Exchange exchange;
    auto api = exchange.api();
    const auto fn = offer(&api, "market:api.sell");
    const auto hook_a = offer(&api, "market:events.a", true);
    const auto hook_b = offer(&api, "market:events.b", true);
    REQUIRE(fn != 0);
    REQUIRE(hook_a != 0);
    REQUIRE(hook_b != 0);

    uint64_t done_ticket = 0, inflight_ticket = 0, queued_ticket = 0, epoch = 0;
    REQUIRE(exchange.request(1, "shop", 0, "market:api.sell", 1, "1", done_ticket, epoch, UINT64_MAX) == nullptr);
    REQUIRE(exchange.request(1, "shop", 0, "market:api.sell", 1, "2", inflight_ticket, epoch, UINT64_MAX) == nullptr);
    REQUIRE(exchange.request(1, "shop", 0, "market:api.sell", 1, "3", queued_ticket, epoch, UINT64_MAX) == nullptr);

    char bytes[64]{};
    emf::lua::LibraryRequest req{};
    REQUIRE(api.take(api.self, fn, &req, bytes, sizeof bytes) == 1);
    CHECK(req.ticket == done_ticket);
    REQUIRE(api.reply(api.self, fn, done_ticket, text_of(R"({"ok":true})"), 0) == 1);
    REQUIRE(api.take(api.self, fn, &req, bytes, sizeof bytes) == 1);
    CHECK(req.ticket == inflight_ticket);

    // Fill the entire 256-slot notice queue from hook_a so hook_b is blocked.
    for (int i = 0; i < 256; ++i) CHECK(api.publish(api.self, hook_a, text_of("1")) == 1);
    CHECK(api.publish(api.self, hook_b, text_of("2")) == 0);

    // Retiring fn preserves the completed reply and fails only unfinished calls.
    api.retire(api.self, fn);
    Exchange::Delivery reply{};
    REQUIRE(exchange.receive(1, done_ticket, reply));
    CHECK(reply.error == nullptr);
    CHECK(reply.value == R"({"ok":true})");
    REQUIRE(exchange.receive(1, inflight_ticket, reply));
    CHECK(std::string_view(reply.error) == "provider_unloaded");
    REQUIRE(exchange.receive(1, queued_ticket, reply));
    CHECK(std::string_view(reply.error) == "provider_unloaded");

    // Retiring hook_a frees its dead queued notices so hook_b can publish immediately.
    api.retire(api.self, hook_a);
    CHECK(api.publish(api.self, hook_b, text_of(R"({"alive":true})")) == 1);
    exchange.begin_step(0);
    Exchange::Subscription sub{"market:events.b", 1, 0, 0};
    size_t idx = 0;
    std::string payload;
    REQUIRE(exchange.read(sub, idx, payload));
    CHECK(payload == R"({"alive":true})");
    CHECK_FALSE(exchange.read(sub, idx, payload));
}

TEST_CASE("Lua libraries: key/side validation, prediction wrong_world and stale-epoch pruning before delivery") {
    Rig r(L"library_edge");
    EmfWorld* const kPrediction = reinterpret_cast<EmfWorld*>(0x10001);
    add_script(r.dir, "edge", R"LUA(
local lib = emf.libraries
assert(not pcall(lib.subscribe, ":", 1, function() end))
assert(not pcall(lib.subscribe, ":member", 1, function() end))
assert(not pcall(lib.subscribe, "mod:", 1, function() end))
assert(not pcall(lib.subscribe, "mod:a:b", 1, function() end))
assert(select(2, lib.subscribe("mod:ev", 1, function() end, "server\0bad")) == "wrong_world")

emf.command("burst", ": queue 32 calls", function(w)
  for i = 1, 32 do
    assert(lib.call(w, "market:api.echo", 1, i, function() error("stale") end))
  end
  assert(select(2, lib.call(w, "market:api.echo", 1, 33, function() end)) == "busy")
end)

emf.command("after_reset", ": call after world reset before deliver_libraries", function(w)
  assert(lib.call(w, "market:api.echo", 1, 99, function(world, v, err)
    assert(not err and v == 99)
    emf.log("after-reset-ok")
  end))
end)

emf.on_tick(function(w)
  if not w:is_server() and not w:is_client() then
    assert(select(2, lib.call(w, "market:api.echo", 1, nil, function() end)) == "wrong_world")
    emf.log("pred-refused")
  end
end)
)LUA");
    Host h(&r.api, r.dir);
    h.load_all();
    auto b = h.library_api();
    auto id = offer(b, "market:api.echo");
    REQUIRE(id != 0);

    // Prediction tick returns wrong_world even with nil payload.
    h.tick(kPrediction);
    CHECK(logged("pred-refused"));

    // Fill all 32 per-script slots via command, then reset the world and immediately run another command
    // BEFORE any tick/deliver_libraries runs: stale-epoch pending calls must be pruned instead of returning busy.
    r.run_command("edge.burst");
    b->reset(b->self, 0);
    id = offer(b, "market:api.echo");
    REQUIRE(id != 0);
    r.run_command("edge.after_reset");

    emf::lua::LibraryRequest q{};
    char data[256]{};
    REQUIRE(b->take(b->self, id, &q, data, sizeof data) == 1);
    CHECK(std::string(data + q.caller_size, q.payload_size) == "99");
    CHECK(b->reply(b->self, id, q.ticket, text_of("99"), 0) == 1);
    h.tick(kServer);
    CHECK(logged("after-reset-ok"));
    CHECK(h.status("edge") == "running");
}

TEST_CASE("Lua libraries: pausing a script on error cancels its pending calls and listeners") {
    Rig r(L"library_pause");
    add_script(r.dir, "fragile", R"LUA(
local step = 0
emf.libraries.subscribe("market:ev", 1, function() error("boom") end)
emf.on_tick(function(w)
  step = step + 1
  if step == 1 then
    assert(emf.libraries.call(w, "market:api.echo", 1, 1, function() error("must not run") end))
  end
end)
)LUA");
    Host h(&r.api, r.dir);
    h.load_all();
    auto b = h.library_api();
    const auto fn = offer(b, "market:api.echo");
    const auto hook = offer(b, "market:ev", true);
    h.tick(kServer);  // queues call
    CHECK(b->publish(b->self, hook, text_of("1")) == 1);
    h.tick(kServer);  // listener errors -> pauses script -> drops pending call
    CHECK(h.status("fragile").rfind("paused:", 0) == 0);
    emf::lua::LibraryRequest q{};
    char data[64]{};
    CHECK(b->take(b->self, fn, &q, data, sizeof data) == 0);
}
