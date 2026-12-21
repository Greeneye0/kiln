// SPDX-License-Identifier: MIT
extern alias rulesapi;
using System.Reflection;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;
using RulesApi = rulesapi::Kiln.Rules;

namespace Kiln.Rules.Tests;

/// <summary>EffectiveRules.FlightPose is the pose in effect (the 12-21 card): a player whose game has not confirmed
/// Levitate flies as Superman on both sides (Held), and Rules.Of says Superman too, as it says 8 m/s for the flight
/// speeds such a game cannot read. Before, Rules.Of said Levitate while both worlds showed Superman.</summary>
public sealed class FlightPoseInEffectTests
{
    // Startup and rule state are process-wide: fresh service assemblies, as UnlimitedFlightTests does.
    private sealed class StartupContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(FlightPoseInEffectTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    [Fact]
    public void RulesOfSaysTheFlightPoseTheGameShows()
    {
        var context = new StartupContext();
        try
        {
            context.LoadFromAssemblyPath(typeof(FlightPoseInEffectTests).Assembly.Location)
                .GetType(typeof(FlightPoseInEffectScenario).FullName!)!.GetMethod(nameof(FlightPoseInEffectScenario.LevitateWaitsForTheGame))!
                .Invoke(null, null);
        }
        catch (TargetInvocationException e) { Assert.Fail(e.InnerException!.ToString()); }
        finally { context.Unload(); }
    }
}

// This type runs only in StartupContext; do not touch the harness in the default load context.
public static class FlightPoseInEffectScenario
{
    private const uint ServerHooks = RulesNative.HookFlight | RulesNative.HookFlightPose | RulesNative.HookFlightKey;

    public static void LevitateWaitsForTheGame()
    {
        using var k = new KilnHarness();
        File.WriteAllText(Path.Combine(k.ConfigDirectory, "rules.json"), """{ "allowCharacterFlight": true }""");
        k.Capabilities.Override(RulesNative.LevitateCapability, true);  // this server shows Levitate
        var ada = k.Players.Join("Ada");
        k.Step();
        using var env = new UnlimitedFlightScenario.Environment(EntityId.None, ServerHooks);
        k.Run(RulesNet.Start);  // autostart had no native transport when the harness booted
        var peer = env.Peer(ada.Entity, NetPeerState.Ready, true);
        RulesNet.FlightCapabilityOf(peer, true);  // Ada's game flies, but has not confirmed Levitate
        using var set = k.Run(() => RulesApi.Apply(ada.Entity,
            new PlayerRules { CharacterFlight = CharacterFlightMode.Unlimited, FlightPose = FlightPose.Levitate }));
        k.Step(6);
        FlightPose Read() => k.Run(() => RulesApi.Of(ada.Entity).FlightPose);
        uint Pushed() => env.ServerFlags & RulesNative.FlightPoseMask;

        Assert.Equal(RulesNative.CharacterFlight, env.ServerFlags & RulesNative.CharacterFlight);
        Assert.Equal(0u, Pushed());  // held at Superman on the server (and in her game's prediction)
        Assert.Equal(FlightPose.Superman, Read());
        Assert.Empty(k.Run(() => RulesApi.Of(ada.Entity).Denied));  // a fallback, not a refusal
        Assert.Contains("flightPose=Superman", k.Run(() => Creative.Effects(ada.Entity)).Single(e => e.Name == "character-flight").Effective);

        // her game confirms the pose hook (kiln:rules message 2): Levitate from the next resolve, read and pushed alike
        RulesNet.ClientHooksOf(peer, RulesNative.HookFlightKey | RulesNative.HookFlightPose);
        k.Step(6);
        Assert.Equal(RulesNative.FlightPoseLevitate, Pushed());
        Assert.Equal(FlightPose.Levitate, Read());

        // and when it no longer says so, Superman again
        RulesNet.ClientHooksOf(peer, RulesNative.HookFlightKey);
        k.Step(6);
        Assert.Equal(0u, Pushed());
        Assert.Equal(FlightPose.Superman, Read());
    }
}
