// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class EmfLuaTests : LibraryHarness
{
    [Fact]
    public void NoBundledLuaDoesNotDisableTheProviderAndKeysAreScoped()
    {
        Plan(Package("example", "quote"));
        EmfLuaHook? hook = null;
        Stage("example", api =>
        {
            api.Provide(Key("example:api.quote"), n => LibraryAnswer<int>.Accept(n));
            var exports = HostAccess.Current!.EmfLua;
            hook = exports.Hook("event.done", 1);
            Assert.Throws<InvalidOperationException>(() => exports.Provide("event.done", 1, (_, value) => value));
            Assert.Throws<ArgumentException>(() => exports.Hook("other:event", 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => exports.Hook("item", 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => exports.Hook("item", 1, LibraryRole.None));
        });
        Publish();
        Step("example", _ => Assert.False(hook!.Publish(JsonSerializer.SerializeToElement(1))));
        Assert.Throws<InvalidOperationException>(() => Owner("example").Mod.ModContext.EmfLua.Hook("late", 1));
    }

    [Fact]
    public void OrdinarySideRolesAndLateRegistrationAreEnforced()
    {
        var previous = HostAccess.Current;
        var clientContext = HostAccess.CreateContext(new ModInfo("client-only", "Client Only", "1", Root) { Side = ModSide.Client },
            Host.OwnerCreate("client-only"), DataDir);
        var serverContext = HostAccess.CreateContext(new ModInfo("server-only", "Server Only", "1", Root) { Side = ModSide.Server },
            Host.OwnerCreate("server-only"), DataDir);
        var bothContext = HostAccess.CreateContext(new ModInfo("both-sides", "Both Sides", "1", Root) { Side = ModSide.Both },
            Host.OwnerCreate("both-sides"), DataDir);
        try
        {
            HostAccess.Current = clientContext;
            Assert.Throws<InvalidOperationException>(() => clientContext.EmfLua.Provide("api.bad", 1, (_, v) => v));
            Assert.Throws<InvalidOperationException>(() => clientContext.EmfLua.Hook("events.bad", 1));
            _ = clientContext.EmfLua.Hook("events.ok", 1, LibraryRole.Client);

            HostAccess.Current = serverContext;
            Assert.Throws<InvalidOperationException>(() => serverContext.EmfLua.Provide("api.bad", 1, (_, v) => v, LibraryRole.Client));
            Assert.Throws<InvalidOperationException>(() => serverContext.EmfLua.Hook("events.bad", 1, LibraryRole.Client));
            _ = serverContext.EmfLua.Hook("events.ok", 1, LibraryRole.Authority);

            HostAccess.Current = bothContext;
            _ = bothContext.EmfLua.Hook("events.shared", 1, LibraryRole.Authority);
            _ = bothContext.EmfLua.Hook("events.shared", 1, LibraryRole.Client);
        }
        finally
        {
            clientContext.Retire();
            serverContext.Retire();
            bothContext.Retire();
            HostAccess.Current = previous;
        }

        // Typed library mod cannot register exports during Tick 1 even before Pump runs.
        Plan(Package("late-lib", "quote"));
        Stage("late-lib", api => api.Provide(Key("late-lib:api.quote"), n => LibraryAnswer<int>.Accept(n)));
        Publish();
        Step("late-lib", _ => Assert.Throws<InvalidOperationException>(() => HostAccess.Current!.EmfLua.Hook("events.late", 1)));
    }

#if KILN_EMF_LUA_FIXTURE
    [DllImport("kiln_lua_fixture")] private static extern nint start_lua();
    [DllImport("kiln_lua_fixture")] private static extern void end_lua();
    [DllImport("kiln_lua_fixture")] private static extern void reload_lua();
    [DllImport("kiln_lua_fixture")] private static extern void change_world(uint kind);
    [DllImport("kiln_lua_fixture")] private static extern nint step_lua([MarshalAs(UnmanagedType.LPUTF8Str)] string code);

    private void Lua(string code)
    {
        var message = Marshal.PtrToStringUTF8(step_lua(code));
        Assert.True(message == null, message);
    }

    private void Run(Action action)
    {
        Host.Services.Add("kiln.emf.libraries", start_lua());
        try { action(); }
        finally
        {
            Runtime.Stop();
            foreach (var owner in _exports) owner.BeginUnload();
            Host.Services.Remove("kiln.emf.libraries");
            end_lua();
        }
    }

    private readonly List<ModContext> _exports = [];
    private EmfLua Exports()
    {
        var mod = HostAccess.Current!;
        _exports.Add(mod);
        return mod.EmfLua;
    }

    [Fact]
    public void PublishedExamplesWorkWithAnOrdinaryModAndNoContractPackage() => Run(() =>
    {
        var previous = HostAccess.Current;
        var mod = new Community.PriceBoardMod();
        var context = HostAccess.CreateContext(new ModInfo("priceboard", "Price Board", "1", Root),
            Host.OwnerCreate("priceboard"), DataDir);
        HostAccess.Bind(mod, context);
        try
        {
            HostAccess.Current = context;
            mod.OnLoad();
            using var reader = new StreamReader(typeof(EmfLuaTests).Assembly.GetManifestResourceStream("lua_quotes.main.lua")!);
            Lua("log={} function emf.log(s) log[s]=true end function emf.on_tick(f) tick=f end");
            Lua(reader.ReadToEnd());
            Lua("tick(prediction_world) tick(client_world) tick(world)"); // Non-server ticks and before the first provider tick.
            context.Tick.RaisePre(Tick(1));
            Lua("tick(prediction_world) tick(client_world) tick(world)");
            context.Tick.RaisePre(Tick(2));
            Lua("assert(log['Total = 15'] and log['Quote requested by lua-shop'] and not log['wrong_world'])");
            Lua("assert(emf.libraries.call(world,'priceboard:api.quote',1,{quantity=-1},function(w,r) refused=r.error end))");
            context.Tick.RaisePre(Tick(3));
            Lua("assert(refused=='quantity_must_be_1_to_100')");
        }
        finally
        {
            context.Retire();
            HostAccess.Current = previous;
        }
        Lua("assert(select(2, emf.libraries.call(world,'priceboard:api.quote',1,{},function() end))=='unavailable')");
    });

    [Fact]
    public void ReadOnlyHookQueuesACopyWithoutInvokingLuaInTheObservation() => Run(() =>
    {
        Plan(Package("bridge", "quote"));
        EmfLuaHook? hook = null;
        Stage("bridge", api =>
        {
            api.Provide(Key("bridge:api.quote"), n => LibraryAnswer<int>.Accept(n));
            hook = Exports().Hook("events.time", 1);
        });
        Publish();
        Step("bridge", _ => { });
        Lua("emf.libraries.subscribe('bridge:events.time',1,function(w,n) stamp=n end)");
        bool accepted = false;
        Step("bridge", _ =>
        {
            using var scope = new LibraryExecution.Observation();
            Assert.False(Game.IsTickThread);
            accepted = hook!.Publish(JsonSerializer.SerializeToElement(9007199254740993L));
            Assert.False(Game.IsTickThread);
        });
        Assert.True(accepted);
        Lua("assert(stamp==9007199254740993)");
        Assert.False(hook!.Publish(JsonSerializer.SerializeToElement(42)));
    });

    [Fact]
    public void LuaCallsAnImportedCSharpLibraryAndHearsTheFinalQuote() => Run(() =>
    {
        Plan(Package("market", "quote"), Package("adapter", uses: "market:quote"));
        var key = Key("market:api.quote");
        string? caller = null, script = null;
        Stage("market", api =>
        {
            api.Provide(key, n =>
            {
                caller = api.Caller;
                return LibraryAnswer<int>.Accept(n - 15);
            });
        });
        Stage("adapter", api =>
        {
            var binding = api.Bind(key);
            var lua = Exports();
            var quoted = lua.Hook("events.quoted", 1);
            lua.Provide("api.quote", 1, (id, request) =>
            {
                script = id;
                var result = binding.TryCall(api.World, request.GetProperty("amount").GetInt32());
                if (!result.Succeeded) throw new InvalidOperationException(result.Reason);
                var value = JsonSerializer.SerializeToElement(result.Value);
                if (!quoted.Publish(value)) throw new InvalidOperationException();
                return value;
            });
        });
        Publish();
        Step("adapter", _ => { });
        Lua("""
            local l = emf.libraries
            local function never() error('unexpected') end
            assert(select(2,l.call(world,'market:api.quote',1,100,never))=='unavailable')
            assert(select(2,l.call(world,'adapter:api.quote',2,100,never))=='version_mismatch')
            l.subscribe('adapter:events.quoted',1,function(w,n) assert(w==world) event=n end)
            assert(l.call(world,'adapter:api.quote',1,{amount=100},function(w,n,err)
              assert(w==world and err==nil) reply=n
            end))
            assert(reply==nil and event==nil)
            """);
        Step("adapter", _ => { });
        Lua("assert(reply==85 and event==85)");
        Assert.Equal("adapter", caller);
        Assert.Equal("lua-shop", script);
        Assert.Empty(Faults);
    });

    [Fact]
    public void DiscardOldRequestsOnScriptReloadWorldChangeAndRetirement() => Run(() =>
    {
        Plan(Package("bridge", "quote"));
        int handled = 0;
        Stage("bridge", api =>
        {
            api.Provide(Key("bridge:api.quote"), n => LibraryAnswer<int>.Accept(n));
            Exports().Provide("echo", 1, (_, input) => { handled++; return input; });
        });
        Publish();
        Step("bridge", _ => { });
        const string Send = "assert(emf.libraries.call(world,'bridge:echo',1,7,function() error('old') end))";
        Lua(Send);
        reload_lua();
        Step("bridge", _ => { });
        Lua(Send);
        change_world(0);
        Step("bridge", _ => { });
        Lua("assert(emf.libraries.call(world,'bridge:echo',1,7,function(_,v,e) reason=e end))");
        Owner("bridge").Mod.ModContext.BeginUnload();
        Lua("assert(reason=='provider_unloaded')");
        Assert.Equal(0, handled);
    });

    [Fact]
    public void LocalRolesFaultsAndQueueLimits() => Run(() =>
    {
        Plan(Package("bridge", "quote", both: true));
        Stage("bridge", api =>
        {
            api.Provide(Key("bridge:api.quote"), n => LibraryAnswer<int>.Accept(n));
            var lua = Exports();
            lua.Provide("echo", 1, (_, input) => input, LibraryRole.Client);
            lua.Provide("fail", 1, (_, _) => throw new InvalidDataException("private detail"), LibraryRole.Client);
        });
        Publish();
        Step("bridge", _ => { });
        Lua("assert(select(2,emf.libraries.call(world,'bridge:echo',1,1,function() end))=='unavailable')");
        Runtime.WorldChanged(LibraryRole.Client, 1, "client");
        Host.ServerWorldThread = () => false;
        change_world(2);
        Step("bridge", _ => { }, LibraryRole.Client);
        Lua("""
            local l=emf.libraries
            count=0
            assert(l.call(world,'bridge:fail',1,false,function(w,v,e) assert(v==nil) reason=e end))
            for n=1,31 do
              assert(l.call(world,'bridge:echo',1,9007199254740993,function(w,v,e)
                assert(v==9007199254740993 and not e) count=count+1
              end))
            end
            assert(select(2,l.call(world,'bridge:echo',1,1,function() end))=='busy')
            """);
        Step("bridge", _ => { }, LibraryRole.Client);
        Lua("assert(count==31 and reason=='provider_error')");
    });

    [Fact]
    public void PackagedPriceBoardLoadsReloadsAndUnloadsCleanlyInModManager() => Run(() =>
    {
        var packagePath = Environment.GetEnvironmentVariable("KILN_EMF_PRICEBOARD_PACKAGE");
        Assert.False(string.IsNullOrWhiteSpace(packagePath));
        Assert.True(File.Exists(packagePath), $"missing packed PriceBoard package at {packagePath}");
        File.Copy(packagePath!, Path.Combine(ModsDir, "priceboard-1.0.0.kiln"));

        using var manager = NewManager(Host);
        ExercisePackagedPriceBoard(manager);
        Assert.Equal(0, manager.CollectAndCountLeaks(out var leaked));
        Assert.Empty(leaked);
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ExercisePackagedPriceBoard(ModManager manager)
    {
        manager.LoadAll();
        var loaded = Assert.Single(manager.Mods);
        Assert.Equal("priceboard", loaded.Id);
        Assert.Equal(0, loaded.Faults);

        using var reader = new StreamReader(typeof(EmfLuaTests).Assembly.GetManifestResourceStream("lua_quotes.main.lua")!);
        Lua("log={} notices=0 function emf.log(s) log[s]=(log[s] or 0)+1 end function emf.on_tick(f) tick=f end");
        Lua(reader.ReadToEnd());
        Lua("tick(prediction_world) tick(client_world) tick(world)");
        manager.Pre(Tick(1), []);
        Lua("tick(prediction_world) tick(client_world) tick(world)");
        manager.Pre(Tick(2), []);
        Lua("assert(log['Total = 15']==1 and log['Quote requested by lua-shop']==1 and not log['wrong_world'])");

        // Reload retires pending requests, keeps the Lua subscription alive, and re-offers the new instance.
        Lua("assert(emf.libraries.call(world,'priceboard:api.quote',1,{quantity=2},function(w,r,e) reload_err=e end))");
        Assert.True(manager.Reload("priceboard", out var reloadError), reloadError);
        Lua("assert(reload_err=='provider_unloaded')");
        manager.Pre(Tick(3), []);
        Lua("assert(emf.libraries.call(world,'priceboard:api.quote',1,{quantity=4},function(w,r,e) assert(not e) after_reload=r.total end))");
        manager.Pre(Tick(4), []);
        Lua("assert(after_reload==20 and log['Quote requested by lua-shop']==2)");

        Assert.True(manager.Unload("priceboard", out _));
        Lua("assert(select(2, emf.libraries.call(world,'priceboard:api.quote',1,{quantity=1},function() end))=='unavailable')");
    }

    [Fact]
    public void WorldLossAndServiceRemovalRetireEndpointsAndBlockPublish() => Run(() =>
    {
        Plan(Package("bridge", "quote"));
        EmfLuaHook? hook = null;
        Stage("bridge", api =>
        {
            api.Provide(Key("bridge:api.quote"), n => LibraryAnswer<int>.Accept(n));
            var lua = Exports();
            hook = lua.Hook("events.note", 1);
            lua.Provide("echo", 1, (_, input) => input);
        });
        Publish();
        Step("bridge", _ => { });
        Lua("assert(emf.libraries.call(world,'bridge:echo',1,1,function(_,v,e) reason=e end))");

        // Managed world ends before native world reset: Publish fails immediately and Pump retires endpoints.
        Runtime.WorldChanged(LibraryRole.Authority, 0, null);
        Step("bridge", _ => Assert.False(hook!.Publish(JsonSerializer.SerializeToElement(1))));
        Lua("assert(reason=='provider_unloaded')");
        Lua("assert(select(2,emf.libraries.call(world,'bridge:echo',1,1,function() end))=='unavailable')");

        // Re-establish world, then drop the native service: Publish returns false without dereferencing stale pointer.
        Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
        Step("bridge", _ => { });
        Step("bridge", _ => Assert.True(hook!.Publish(JsonSerializer.SerializeToElement(2))));
        Host.Services.Remove("kiln.emf.libraries");
        Step("bridge", _ => Assert.False(hook!.Publish(JsonSerializer.SerializeToElement(3))));
    });

    [Fact]
    public void EmptyOversizedRepliesLogWarningAndHandlerContextsStayIsolated() => Run(() =>
    {
        var local = new AsyncLocal<string?> { Value = "outer" };
        var outerSync = new SynchronizationContext();
        var seenSync = false;
        string? seenLocal = null;
        var previousSync = SynchronizationContext.Current;
        var previousMod = HostAccess.Current;
        var context = HostAccess.CreateContext(new ModInfo("diag", "Diag", "1", Root), Host.OwnerCreate("diag"), DataDir);
        try
        {
            HostAccess.Current = context;
            context.EmfLua.Provide("empty", 1, (_, _) => default);
            context.EmfLua.Provide("huge", 1, (_, _) => JsonSerializer.SerializeToElement(new string('a', 17000)));
            context.EmfLua.Provide("mutate", 1, (_, v) =>
            {
                local.Value = "mutated";
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                return v;
            });
            context.EmfLua.Provide("probe", 1, (_, v) =>
            {
                seenLocal = local.Value;
                seenSync = ReferenceEquals(SynchronizationContext.Current, outerSync);
                return v;
            });
            context.Tick.RaisePre(Tick(1));
            Lua("""
                local l = emf.libraries
                assert(l.call(world,'diag:empty',1,1,function(_,v,e) assert(v==nil) err_empty=e end))
                assert(l.call(world,'diag:huge',1,1,function(_,v,e) assert(v==nil) err_huge=e end))
                assert(l.call(world,'diag:mutate',1,1,function(_,v,e) assert(not e and v==1) end))
                assert(l.call(world,'diag:probe',1,2,function(_,v,e) assert(not e and v==2) end))
                """);
            SynchronizationContext.SetSynchronizationContext(outerSync);
            context.Tick.RaisePre(Tick(2));
            Assert.Same(outerSync, SynchronizationContext.Current);
            Assert.Equal("outer", local.Value);
            Assert.True(seenSync);
            Assert.Equal("outer", seenLocal);
            Lua("assert(err_empty=='provider_error' and err_huge=='provider_error')");
            Assert.True(Host.Has("diag:empty v1 returned an empty or oversized reply"), Host.Dump());
            Assert.True(Host.Has("diag:huge v1 returned an empty or oversized reply"), Host.Dump());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSync);
            context.Retire();
            HostAccess.Current = previousMod;
        }
    });
#endif
}
