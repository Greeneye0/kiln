// SPDX-License-Identifier: MIT
// v1-gate-local: localPlayer.input's typed builder (csBuilder PlayInput) beside the published key-only LocalPlayer.Input.
// The key-only builder keeps its one signature, its method group and its {} (GateActionsTests checks those); PlayInput takes
// the step first, then the optional arguments in the schema's order, and leaves a null one out of the request.
using Kiln;
using Xunit;

namespace Kiln.GateTests;

public sealed class LocalGateBuildersTests
{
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
}
