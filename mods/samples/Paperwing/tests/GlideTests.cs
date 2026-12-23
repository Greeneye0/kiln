// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;
using Xunit;

namespace Paperwing.Tests;

public sealed class GlideTests
{
    private static readonly Vector3 Ahead = Vector3.UnitZ;

    [Fact]
    public void ADiveGainsSpeedAndAClimbCostsIt()
    {
        var level = Glide.Next(Ahead * 20, Ahead, 1);
        var dive = Glide.Next(Ahead * 20, new Vector3(0, -0.5f, 0.866f), 1);
        var climb = Glide.Next(Ahead * 20, new Vector3(0, 0.5f, 0.866f), 1);
        Assert.InRange(level.Length(), 19.5f, 19.7f);
        Assert.True(dive.Length() > 24);
        Assert.True(climb.Length() < 15);
        Assert.True(dive.Y < 0 && climb.Y > 0);
    }

    [Fact]
    public void TheSpeedStaysBetweenItsEnds()
    {
        Assert.Equal(Glide.Slowest, Glide.Next(Ahead * 6, Vector3.UnitY, 1).Length(), 3f);
        Assert.Equal(Glide.Fastest, Glide.Next(Ahead * 40, -Vector3.UnitY, 1).Length(), 3f);
    }

    [Fact]
    public void WithoutALookTheWayIsKept()
    {
        var way = Glide.Next(new Vector3(10, 0, 0), Vector3.Zero, 0);
        Assert.Equal(new Vector3(10, 0, 0), way);
        Assert.True(Glide.Next(Vector3.Zero, Vector3.Zero, 0).Z > 0);
    }

    [Fact]
    public void ATakeOffKeepsTheGroundSpeedAndAddsAClimb()
    {
        Assert.Equal(new Vector3(0, 4, 12), Glide.Launch(new Vector3(0, 0, 12), Ahead));
        // from a stand it goes where the rider looks, at the slowest speed it flies
        Assert.Equal(new Vector3(Glide.Slowest, 4, 0), Glide.Launch(Vector3.Zero, new Vector3(0.6f, -0.8f, 0)));
    }

    [Fact]
    public void TheLooksFollowTheWayOfFlying()
    {
        Assert.Equal("Hover", Glide.Look(Ahead * 6));
        Assert.Equal("Glide", Glide.Look(Ahead * 20));
        Assert.Equal("Glide", Glide.Look(new Vector3(0, -10, 17)));
        Assert.Equal("Flap", Glide.Look(new Vector3(0, 10, 17)));
    }

    [Fact]
    public void AFastArrivalRunsOffAndASlowOneSettles()
    {
        Assert.Equal(LandingStyle.Running, Glide.LandingFor(12));
        Assert.Equal(LandingStyle.Settle, Glide.LandingFor(1));
    }
}
