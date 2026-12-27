// SPDX-License-Identifier: MIT
// v1-gate-local: the typed builders beside the published key-only ones: localPlayer.input's PlayInput, localUi.provider's
// RemoveProvider and localUi.gemForge's SetGemForgeSockets (csBuilder). The key-only builders keep their one signature, their
// method group and their {} (GateActionsTests checks those); a typed one takes its needed argument first, then the optional
// ones in the schema's order, and leaves a null one out of the request.
using Kiln;
using Xunit;

namespace Kiln.GateTests;

public sealed class LocalGateBuildersTests
{
    [Fact]
    public void LightReachUsesAWorldKeyAndBothDistances()
    {
        Assert.Equal(new GateAction("localRender[world].setLightReach", """{"min":42,"max":64}"""),
            LocalRender.SetLightReach(GateKey.World, 42, 64));
        Assert.Equal(new GateAction("localRender[world].clearLightReach", "{}"),
            LocalRender.ClearLightReach(GateKey.World));
    }

    [Fact]
    public void GameUiRemainsKeyOnly()
    {
        var inferred = LocalRender.GameUi;
        Func<GateKey, GateAction> typed = LocalRender.GameUi;
        var record = new GateAction("localRender[world].gameUi", "{}");
        Assert.Equal(record, LocalRender.GameUi(key: GateKey.World));
        Assert.Equal(record, inferred(GateKey.World));
        Assert.Equal(record, typed(GateKey.World));
    }

    [Fact]
    public void PlayInputCarriesTheStepBesideTheKeyOnlyInput()
    {
        var world = GateKey.World;
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"press","action":"jump"}"""),
            LocalPlayer.PlayInput(world, "press", action: "jump"));
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"press","action":"dodge","samples":3,"directionX":-1,"directionY":0.5}"""),
            LocalPlayer.PlayInput(world, "press", action: "dodge", samples: 3, directionX: -1, directionY: 0.5));
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"hold","action":"block","whileUnfocused":true}"""),
            LocalPlayer.PlayInput(world, "hold", action: "block", whileUnfocused: true));
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"release","action":"block","whileUnfocused":false}"""),
            LocalPlayer.PlayInput(world, "release", action: "block", whileUnfocused: false));
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"select","slot":-1,"relative":true}"""),
            LocalPlayer.PlayInput(world, "select", slot: -1, relative: true));
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"select","slot":0}"""),
            LocalPlayer.PlayInput(world, "select", slot: 0));
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":"selectAmmo","slot":2}"""),
            LocalPlayer.PlayInput(world, "selectAmmo", slot: 2));
        // the request's own words reach the Gate as they are: the Gate's schema check and the binder refuse what is wrong
        Assert.Equal(new GateAction("localPlayer[world].input", """{"step":""}"""), LocalPlayer.PlayInput(world, ""));

        // each is a method group of its own: the key-only one still infers, the typed one binds to its own delegate
        var input = LocalPlayer.Input;
        Func<GateKey, string, string?, long?, double?, double?, long?, bool?, bool?, GateAction> play = LocalPlayer.PlayInput;
        Assert.Equal(new GateAction("localPlayer[world].input", "{}"), input(world));
        Assert.Equal(LocalPlayer.PlayInput(world, "press", "jump"), play(world, "press", "jump", null, null, null, null, null, null));
    }

    [Fact]
    public void RemoveProviderCarriesTheHandleAsFullPrecisionText()
    {
        var world = GateKey.World;
        // a kiln.ui.values handle is (0x5576 << 48) | sequence: above 2^53, so it travels as decimal text, never a JSON number
        const ulong handle = (0x5576ul << 48) | 1;
        Assert.Equal(new GateAction("localUi[world].provider", """{"handle":"6158109540475731969"}"""),
            LocalUi.RemoveProvider(world, handle.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(new GateAction("localUi[world].provider", """{"handle":"18446744073709551615"}"""),
            LocalUi.RemoveProvider(world, ulong.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var provider = LocalUi.Provider;
        Func<GateKey, string, GateAction> remove = LocalUi.RemoveProvider;
        Assert.Equal(new GateAction("localUi[world].provider", "{}"), provider(world));  // the old call: refused for its missing handle
        Assert.Equal(LocalUi.RemoveProvider(world, "7"), remove(world, "7"));
    }

    [Fact]
    public void SetGemForgeSocketsCarriesTheCategoryMask()
    {
        var world = GateKey.World;
        Assert.Equal(new GateAction("localUi[world].gemForge", """{"categories":5}"""), LocalUi.SetGemForgeSockets(world, 5));
        Assert.Equal(new GateAction("localUi[world].gemForge", """{"categories":0}"""), LocalUi.SetGemForgeSockets(world, 0));
        Assert.Equal(new GateAction("localUi[world].gemForge", """{"categories":16383}"""), LocalUi.SetGemForgeSockets(world, 16383));
        var gemForge = LocalUi.GemForge;
        Func<GateKey, long, GateAction> set = LocalUi.SetGemForgeSockets;
        Assert.Equal(new GateAction("localUi[world].gemForge", "{}"), gemForge(world));
        Assert.Equal(LocalUi.SetGemForgeSockets(world, 2), set(world, 2));
    }
}
