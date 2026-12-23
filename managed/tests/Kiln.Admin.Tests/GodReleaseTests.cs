// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Admin.Tests;

/// <summary>Kiln.Admin's god op is the player's, never the slot's: entity ids are reused by the next player who joins.
/// The real mod, loaded in a KilnHarness (fake players and fake kiln.combat), driven over KAP/1 as the launcher does. Each
/// scenario runs in its own load context: a harness starts Kiln services (Kiln.Saves among them) whose process-wide state
/// the other tests here must not see.</summary>
public sealed class GodReleaseTests
{
    private sealed class Isolated() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(GodReleaseTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    [Fact]
    public void God_mode_ends_when_the_player_leaves_and_never_passes_to_the_next_player_in_the_slot() =>
        RunIsolated(nameof(GodReleaseScenarios.LeaveAndReuse));

    internal static void RunIsolated(string scenario, Type? scenarios = null)
    {
        var context = new Isolated();
        try
        {
            context.LoadFromAssemblyPath(typeof(GodReleaseTests).Assembly.Location)
                .GetType((scenarios ?? typeof(GodReleaseScenarios)).FullName!)!.GetMethod(scenario)!.Invoke(null, null);
        }
        catch (TargetInvocationException e) { Assert.Fail(e.InnerException!.ToString()); }
        finally { context.Unload(); }
    }
}

public static class GodReleaseScenarios
{
    internal sealed class Server : IDisposable
    {
        public readonly KilnHarness K = new();
        public readonly KapClient Kap;

        public readonly string Data;

        /// <param name="seed">Called with kiln/data/kiln-admin before Kiln.Admin loads (files it reads at load).</param>
        public Server(Action<string>? seed = null)
        {
            var data = Data = Path.Combine(K.DataDirectory, "kiln-admin");
            Directory.CreateDirectory(data);
            seed?.Invoke(data);
            File.WriteAllText(Path.Combine(data, "config.json"), new JsonObject
            {
                ["bridge"] = Path.Combine(K.ServerDirectory, "bridge"),
                ["tcp"] = new JsonObject { ["enabled"] = true, ["port"] = 0 },
            }.ToJsonString());
            K.Load<AdminMod>(new ModManifest("kiln-admin") { Name = "Kiln Admin", Version = "0.2.0" });
            K.Step(2);
            var endpoint = Directory.EnumerateFiles(K.KilnDirectory, "endpoint.json", SearchOption.AllDirectories).Single();
            var port = JsonNode.Parse(File.ReadAllText(endpoint))!["port"]!.GetValue<int>();
            var token = Path.Combine(Path.GetDirectoryName(endpoint)!, AdminToken.FileName);
            var connect = Task.Run(() => new KapClient(port, token));
            var until = Environment.TickCount64 + 30_000;
            while (!connect.IsCompleted && Environment.TickCount64 < until) K.Step();
            Kap = connect.Result;
        }

        public JsonObject Ok(string op, JsonObject args)
        {
            var r = Kap.Call(op, args, () => K.Step());
            Assert.True(r["ok"]?.GetValue<bool>() == true, $"{op}: {r.ToJsonString()}");
            return (JsonObject)r["data"]!;
        }

        public bool God(EntityId e) => K.Run(() => Combat.IsInvulnerable(e));

        public void Dispose()
        {
            Kap.Dispose();
            K.Dispose();
        }
    }

    public static void LeaveAndReuse()
    {
        using var s = new Server();
        var k = s.K;
        var alice = k.Players.Join("Alice");
        k.Step();
        k.Combat.SetHealth(alice.Entity, 100, 100);
        Assert.True(s.Ok("god", new JsonObject { ["entity"] = alice.Entity.Value, ["on"] = true })["god"]!.GetValue<bool>());
        k.Step(30);
        Assert.True(s.God(alice.Entity), "god mode must stay while its player is in game");

        alice.Leave();
        k.Step(2);
        Assert.False(s.God(alice.Entity), "god mode outlived its player");
        var bob = k.Players.Join("Bob");
        k.Step(2);
        Assert.Equal(alice.Entity, bob.Entity);  // the slot, and with it the entity id, is Alice's old one
        k.Combat.SetHealth(bob.Entity, 100, 100);
        Assert.False(s.God(bob.Entity), "Bob inherited Alice's god mode through the reused entity id");
        k.Combat.Hit(bob.Entity, 30);
        k.Step(3);
        Assert.Equal(70, k.Combat.Health(bob.Entity)!.Current);
    }
}
