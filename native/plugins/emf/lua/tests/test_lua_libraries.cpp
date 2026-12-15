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
