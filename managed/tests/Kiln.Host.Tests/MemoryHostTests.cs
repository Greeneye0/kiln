// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>When the host writes the memory line: at once at the start, when the mods are loaded and when a world starts, and
/// never on the thread that starts, loads or steps (the game's).</summary>
public sealed class MemoryHostTests : ModsFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class Said
    {
        private readonly List<(string Text, int Thread)> _lines = [];
        public void Add(string text)
        {
            lock (_lines) _lines.Add((text, Environment.CurrentManagedThreadId));
        }
        public (string Text, int Thread)[] Wait(int count)
        {
            for (var until = Environment.TickCount64 + 20_000; Environment.TickCount64 < until; Thread.Sleep(5))
                lock (_lines)
                    if (_lines.Count >= count) return [.. _lines];
            lock (_lines) return [.. _lines];
        }
    }

    [Fact]
    public void The_line_comes_at_the_start_with_the_mods_and_with_a_world_on_a_pool_thread()
    {
        var said = new Said();
        using var mods = NewManager(new FakeHost());
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        void Set(string field, object value) => typeof(HostRuntime).GetField(field, Private)!.SetValue(host, value);
        void Call(string method) => typeof(HostRuntime).GetMethod(method, Private)!.Invoke(host, null);
        Set("_mods", mods);
        Set("_gameMemory", new GameMemoryLines(said.Add, _ => null, () => 0));
        var readers = 0;
        Set("_memory", new MemoryAccount(() =>
        {
            Assert.Equal(1, Interlocked.Increment(ref readers));  // one look at a time
            Thread.Sleep(20);
            Interlocked.Decrement(ref readers);
            return new() { Dotnet = 1 << 20 };
        }, () => [], said.Add, null, "client", (_, _) => { }));
        var inline = OffTickPoller.InlineForTests;
        OffTickPoller.InlineForTests = false;
        try
        {
            Call("StartMemoryLook");
            var first = said.Wait(1);
            Assert.Equal("memory use: .NET 1 MB", Assert.Single(first).Text);
            Thread.Sleep(50);
            Call("MemoryWithMods");
            Assert.Equal(2, said.Wait(2).Length);
            Thread.Sleep(50);
            Call("MemoryAtWorldStart");  // a hosted game starts three worlds within a moment
            Call("MemoryAtWorldStart");
            Call("MemoryAtWorldStart");
            var all = said.Wait(3);
            Thread.Sleep(200);
            Assert.Equal(3, said.Wait(3).Length);
            Assert.All(all, l => Assert.NotEqual(Environment.CurrentManagedThreadId, l.Thread));
        }
        finally
        {
            OffTickPoller.InlineForTests = inline;
            ((OffTickPoller?)typeof(HostRuntime).GetField("_memoryLook", Private)!.GetValue(host))?.Dispose();
        }
    }

    /// <summary>Only a client hears of world starts (it alone subscribes to world events). A dedicated server loads its mods
    /// from its world's first step, so that is its world start: a reading a minute later replaces its earlier record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dedicated_servers_world_starts_when_its_mods_load(bool client)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-memory-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var state = Path.Combine(dir, "memory.json");
            var side = client ? "client" : "server";
            var before = "{\"format\":1,\"side\":\"" + side + "\",\"started\":\"2026-12-25T10:00:00Z\",\"peaks\":{\"process\":" + (10L << 30) +
                         ",\"commit\":" + (12L << 30) + "}}";
            File.WriteAllText(state, before);
            using var mods = NewManager(new FakeHost());
            var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
            void Set(string field, object value) => typeof(HostRuntime).GetField(field, Private)!.SetValue(host, value);
            var t = 0L;
            var account = new MemoryAccount(() => new() { Process = 1L << 30 }, () => [], _ => { }, state, side,
                static (path, text) => File.WriteAllText(path, text), () => t);
            Set("_mods", mods);
            Set("_client", client);
            Set("_memory", account);
            typeof(HostRuntime).GetMethod("MemoryWithMods", Private)!.Invoke(host, null);
            t = MemoryAccount.WorldFilledMs;
            account.Minute();
            Assert.Equal(client, File.ReadAllText(state) == before);  // a client's world start comes with its world event
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
