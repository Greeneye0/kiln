// SPDX-License-Identifier: MIT
// Review of G2 (the review of G1a, "What G2 must change"): Kiln.Host tells the Gate where a hot reload begins and ends, so a
// reload slower than one Gate turn is not taken for an unload (the old owner's values reverted, its holds released). The call
// goes through kiln.internal.registry v4's gate_reload, which kiln-content.dll relays to kiln.internal.gate mod_reload.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class GateReloadTests : ModsFixture
{
    private static readonly List<(string Mod, uint Phase, int Revoked)> Calls = [];
    private static FakeHost? _host;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GateReload(KilnStr mod, uint phase)
    {
        lock (Calls) Calls.Add((mod.ToString(), phase, _host?.Revoked.Count ?? -1));
        return 0;
    }

    // kiln.internal.registry v4 (88 bytes): v3's members, then gate_reload at offset 80. Written by offset, so this test reads
    // the table as kiln-content.dll publishes it.
    private static nint TableV4()
    {
        var t = (byte*)NativeMemory.AllocZeroed(88);
        *(uint*)t = 88;
        *(uint*)(t + 4) = 4;
        *(delegate* unmanaged[Cdecl]<KilnStr, uint, int>*)(t + 80) = &GateReload;
        return (nint)t;
    }

    private static int _orders;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetOrder(KilnStr order)
    {
        ++_orders;
        return 0;
    }

    // live-balance 4d: kiln-content.dll publishes v5 (96 bytes, balance_revision at 88 for Kiln.Content's content sync), and since
    // 0.2.0-dev.32.17 v6 (104 bytes, host10s: export_revision at 96, the content sync's too), and v7 (136 bytes, null-item: the four
    // missing_* members at 104, the content sync's); Kiln.Host hands the load order to each as to v4 (88 bytes), and the Gate's reload
    // call still takes each.
    [Theory]
    [InlineData(4u, 88u)]
    [InlineData(5u, 96u)]
    [InlineData(6u, 104u)]
    [InlineData(7u, 136u)]
    public void The_load_order_goes_to_kiln_internal_registry_v4_to_v7(uint version, uint size)
    {
        InstallHello();
        var host = new FakeHost();
        var t = (byte*)NativeMemory.AllocZeroed(size);
        try
        {
            *(uint*)t = size;
            *(uint*)(t + 4) = version;
            *(delegate* unmanaged[Cdecl]<KilnStr, int>*)(t + 8) = &SetOrder;
            *(delegate* unmanaged[Cdecl]<KilnStr, uint, int>*)(t + 80) = &GateReload;
            host.Services["kiln.internal.registry"] = (nint)t;
            using var mods = NewManager(host);
            mods.LoadAll();
            _orders = 0;
            var lines = new List<string>();
            RegistryHost.Run((name, min) => host.Services.GetValueOrDefault(name), mods, null, (_, line) => lines.Add(line));
            Assert.Equal(1, _orders);
            Assert.DoesNotContain(lines, l => l.Contains("folders' order", StringComparison.Ordinal));
            lock (Calls) Calls.Clear();
            RegistryHost.GateReload((name, min) => host.Services.GetValueOrDefault(name), ["sample-hello"], 1, (_, _) => { });
            lock (Calls) Assert.Single(Calls);
        }
        finally
        {
            NativeMemory.Free(t);
        }
    }

    [Fact]
    public void An_unknown_registry_host_version_is_not_called_for_order_or_reload()
    {
        var t = (byte*)NativeMemory.AllocZeroed(144);
        try
        {
            *(uint*)t = 144;
            *(uint*)(t + 4) = 8;  // v7 (136 bytes) is the null-item build's
            *(delegate* unmanaged[Cdecl]<KilnStr, int>*)(t + 8) = &SetOrder;
            *(delegate* unmanaged[Cdecl]<KilnStr, uint, int>*)(t + 80) = &GateReload;
            var host = new FakeHost();
            using var mods = NewManager(host);
            _orders = 0;
            lock (Calls) Calls.Clear();
            RegistryHost.Run((_, _) => (nint)t, mods, null, (_, _) => { });
            Assert.Equal(0, _orders);
            RegistryHost.GateReload((_, _) => (nint)t, ["sample-hello"], 1, (_, _) => { });
            lock (Calls) Assert.Empty(Calls);
        }
        finally
        {
            NativeMemory.Free(t);
        }
    }

    [Theory]
    [InlineData(4u, 88u, true)]
    [InlineData(5u, 96u, true)]
    [InlineData(6u, 104u, true)]
    [InlineData(7u, 136u, true)]
    [InlineData(8u, 144u, false)]
    public void Runtime_passes_use_only_known_registry_host_versions(uint version, uint size, bool supported)
    {
        using var registry = new FakeRegistry { OffTick = true };
        registry.Internal->Version = version;
        registry.Internal->Size = size;
        var native = new RegistryNative(registry.Host);
        Assert.Equal("10", native.ReadPass(1, "items", "game:wood", "maxStackSize"));
        Assert.Equal(supported, registry.PassReads != 0);
        Assert.Equal(supported, native.OffTickAvailable);
    }

    public override void Dispose()
    {
        _host = null;
        lock (Calls) Calls.Clear();
        base.Dispose();
    }

    [Fact]
    public void A_reload_tells_the_gate_where_it_begins_and_ends_for_the_mod_and_its_dependents()
    {
        InstallLibSet();
        var host = new FakeHost();
        _host = host;
        var table = TableV4();
        host.Services["kiln.internal.registry"] = table;
        try
        {
            using var mods = NewManager(host);
            mods.LoadAll();
            Assert.Equal(["sample-lib", "sample-consumer", "sample-tests"], mods.Mods.Select(m => m.Id));
            var revokedBefore = host.Revoked.Count;
            mods.Pre(Tick(1), []);
            Assert.True(mods.Reload("sample-lib", out var error), error);
            List<(string Mod, uint Phase, int Revoked)> calls;
            lock (Calls) calls = [.. Calls];
            var begins = calls.Where(c => c.Phase == 1).ToList();
            var ends = calls.Where(c => c.Phase == 2).ToList();
            Assert.True(begins.Select(c => c.Mod).Order().SequenceEqual(["sample-consumer", "sample-lib", "sample-tests"]), string.Join(", ", calls));
            Assert.True(ends.Select(c => c.Mod).Order().SequenceEqual(["sample-consumer", "sample-lib", "sample-tests"]), string.Join(", ", calls));
            // BEGIN before any of the old owners retired, END after the new ones loaded
            Assert.All(begins, b => Assert.Equal(revokedBefore, b.Revoked));
            Assert.All(ends, e => Assert.Equal(revokedBefore + 3, e.Revoked));
            Assert.True(calls.FindLastIndex(c => c.Phase == 1) < calls.FindIndex(c => c.Phase == 2), string.Join(", ", calls));
            Assert.Equal(["sample-lib", "sample-consumer", "sample-tests"], mods.Mods.Select(m => m.Id));
        }
        finally
        {
            NativeMemory.Free((void*)table);
        }
    }

    // review of G2: a mod's generation is a composition input of the start (its order row, the stage's partition, the store's band,
    // the Gate's owner table); a hot reload of a build of the other generation keeps the start's until a restart, and says so
    [Fact]
    public void A_reload_of_a_build_of_the_other_generation_says_its_edits_keep_the_starts()
    {
        var dir = InstallHello();
        var path = Path.Combine(dir, Manifest.FileName);
        var host = new FakeHost();
        using var mods = NewManager(host);
        mods.LoadAll();
        var start = GateGeneration.Of(Manifest.Parse(File.ReadAllText(path)));
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["gate"] = 1 - start;
        File.WriteAllText(path, node.ToJsonString());
        mods.Pre(Tick(1), []);
        Assert.True(mods.Reload("hello", out var error), error);
        Assert.True(host.Has($"reload hello: its new build is generation {1 - start}"), host.Dump());
        Assert.True(host.Has($"keep generation {start} until the game (or the server) restarts"), host.Dump());
        // a build of the start's generation again: nothing said
        node["gate"] = start;
        File.WriteAllText(path, node.ToJsonString());
        var lines = host.Lines.Count;
        mods.Pre(Tick(2), []);
        Assert.True(mods.Reload("hello", out error), error);
        lock (host.Lines) Assert.DoesNotContain(host.Lines.Skip(lines), l => l.Contains("its new build is generation", StringComparison.Ordinal));
    }

    private static int Ends(string mod)
    {
        lock (Calls) return Calls.Count(c => c.Mod == mod && c.Phase == KilnRegistryHostApi.GateReloadEnd);
    }

    // READ-NATIVE A3: an unload that throws after the Gate was told the reload began (a host-side throw; a mod's own exceptions
    // in OnUnload are caught) still tells it the reload ended, once: the old owners' values go one grace later instead of
    // staying "reloading" for the session. The shutdown after it sends no second END
    [Fact]
    public void An_unload_that_throws_after_the_reload_began_still_ends_it_once()
    {
        InstallHello();
        var host = new FakeHost();
        _host = host;
        var table = TableV4();
        host.Services["kiln.internal.registry"] = table;
        try
        {
            using var mods = NewManager(host);
            mods.LoadAll();
            mods.Pre(Tick(1), []);
            // the host fails at the end of the old copy's unload (its log line), after its owner was revoked
            host.OnLine = line =>
            {
                if (line.StartsWith("mod hello unloaded", StringComparison.Ordinal)) throw new InvalidOperationException("host fault");
            };
            try { Assert.Throws<InvalidOperationException>(() => mods.Reload("hello", out _)); }
            finally { host.OnLine = null; }
            List<(string Mod, uint Phase, int Revoked)> calls;
            lock (Calls) calls = [.. Calls];
            Assert.True(calls.Count(c => c.Mod == "hello" && c.Phase == KilnRegistryHostApi.GateReloadBegin) == 1 && Ends("hello") == 1,
                string.Join(", ", calls));
            Assert.True(calls.FindIndex(c => c.Phase == KilnRegistryHostApi.GateReloadBegin) <
                        calls.FindIndex(c => c.Phase == KilnRegistryHostApi.GateReloadEnd), string.Join(", ", calls));
            mods.UnloadAll("test shutdown");
            Assert.Equal(1, Ends("hello"));
        }
        finally
        {
            NativeMemory.Free((void*)table);
        }
    }

    // A reload whose load still waits for its unload at shutdown: the shutdown sends its END, once, and the unload that
    // finishes then loads nothing and sends no second one
    [Fact]
    public void A_reload_left_open_at_shutdown_ends_once()
    {
        InstallHello();
        var host = new FakeHost();
        _host = host;
        var table = TableV4();
        host.Services["kiln.internal.registry"] = table;
        try
        {
            using var mods = NewManager(host);
            mods.LoadAll();
            mods.Pre(Tick(1), []);
            var held = true;
            mods.Find("hello")!.ModContext.UnloadStarting += () => held ? "fixture call" : null;
            var r = mods.ReloadCore("hello");
            Assert.True(r.Ok && r.Message.Contains("its unload waits", StringComparison.Ordinal), r.Message);
            Assert.Equal(0, Ends("hello"));
            held = false;
            mods.UnloadAll("test shutdown");
            Assert.Equal(1, Ends("hello"));
            mods.Pre(Tick(2), []);
            Assert.Equal(1, Ends("hello"));
            Assert.Null(mods.Find("hello"));
        }
        finally
        {
            NativeMemory.Free((void*)table);
        }
    }

    private static int Begins(string mod)
    {
        lock (Calls) return Calls.Count(c => c.Mod == mod && c.Phase == KilnRegistryHostApi.GateReloadBegin);
    }

    // Review of A3 (round 1): a second reload of a mod whose first reload's unload still waits (a package polled twice, a console
    // reload twice) tells the Gate a reload began again. Each BEGIN gets its own END, and both come in the one Pre where the unload
    // finishes, before that step's Gate turn: the Gate keeps reloads as a set, so no turn sees the first END while the second is
    // open. The mod runs once afterwards
    [Fact]
    public void Two_reloads_of_a_mod_whose_unload_waits_each_end_once_in_the_pre_it_finishes()
    {
        InstallHello();
        var host = new FakeHost();
        _host = host;
        var table = TableV4();
        host.Services["kiln.internal.registry"] = table;
        try
        {
            using var mods = NewManager(host);
            mods.LoadAll();
            mods.Pre(Tick(1), []);
            var held = true;
            mods.Find("hello")!.ModContext.UnloadStarting += () => held ? "fixture call" : null;
            var first = mods.ReloadCore("hello");
            var second = mods.ReloadCore("hello");
            Assert.True(first.Ok && first.Message.Contains("its unload waits", StringComparison.Ordinal), first.Message);
            Assert.True(second.Ok && second.Message.Contains("its unload waits", StringComparison.Ordinal), second.Message);
            Assert.Equal(2, Begins("hello"));
            Assert.Equal(0, Ends("hello"));
            mods.Pre(Tick(2), []);
            Assert.Equal(0, Ends("hello"));
            held = false;
            mods.Pre(Tick(3), []);
            Assert.True(Ends("hello") == 2, host.Dump());
            Assert.Single(mods.Mods, m => m.Id == "hello");
            mods.Pre(Tick(4), []);
            mods.UnloadAll("test shutdown");
            Assert.Equal(2, Begins("hello"));
            Assert.Equal(2, Ends("hello"));
        }
        finally
        {
            NativeMemory.Free((void*)table);
        }
    }

    // ... and both left open at shutdown: one END each (before, the reloads were kept by mod id, so the second overwrote the
    // first and the shutdown sent one END for two BEGINs)
    [Fact]
    public void Two_reloads_of_a_mod_left_open_at_shutdown_each_end_once()
    {
        InstallHello();
        var host = new FakeHost();
        _host = host;
        var table = TableV4();
        host.Services["kiln.internal.registry"] = table;
        try
        {
            using var mods = NewManager(host);
            mods.LoadAll();
            mods.Pre(Tick(1), []);
            var held = true;
            mods.Find("hello")!.ModContext.UnloadStarting += () => held ? "fixture call" : null;
            Assert.True(mods.ReloadCore("hello").Ok);
            Assert.True(mods.ReloadCore("hello").Ok);
            Assert.Equal(2, Begins("hello"));
            held = false;
            mods.UnloadAll("test shutdown");
            Assert.Equal(2, Ends("hello"));
            mods.Pre(Tick(2), []);
            Assert.Equal(2, Ends("hello"));
            Assert.Null(mods.Find("hello"));
        }
        finally
        {
            NativeMemory.Free((void*)table);
        }
    }

    [Fact]
    public void A_refused_reload_tells_the_gate_nothing_and_a_plain_unload_is_no_reload()
    {
        InstallHello();
        var host = new FakeHost();
        _host = host;
        var table = TableV4();
        host.Services["kiln.internal.registry"] = table;
        try
        {
            using var mods = NewManager(host);
            mods.LoadAll();
            Assert.False(mods.Reload("no-such-mod", out _));
            // a new version this process can never load is refused before the old owners' reload begins
            var manifest = Path.Combine(ModsDir, "hello", Manifest.FileName);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            json["features"] = new System.Text.Json.Nodes.JsonArray("no.such.feature");
            File.WriteAllText(manifest, json.ToJsonString());
            Assert.False(mods.Reload("hello", out var refused));
            Assert.Contains("needs feature no.such.feature, unavailable on this game build", refused);
            Assert.Empty(host.Revoked);
            Assert.True(mods.Unload("hello", out _));
            lock (Calls) Assert.Empty(Calls);
        }
        finally
        {
            NativeMemory.Free((void*)table);
        }
    }
}
