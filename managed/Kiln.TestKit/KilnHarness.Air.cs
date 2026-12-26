// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Run one glider step against the server's air currents. It ends at <paramref name="clock"/> and is
    /// <paramref name="ticks"/> 60ths of a second long, one to three, as a server can group them. Supply the position
    /// before collision, repeat a clock to replay it, or mark it as prediction to compare both sides. Confirmation
    /// belongs to the connection. The fake returns the contribution and leaves the player's test position alone.
    /// A closed wing, a seat and death give no reading, as in the game. Since mod API 0.2.80
    /// (0.2.0-dev.33.37).</summary>
    public AirReading AirStep(EntityId player, uint clock, WorldPosition position, bool gliding = true,
        bool seated = false, bool dead = false, bool confirmed = true, bool prediction = false, int ticks = 1)
    {
        if (ticks is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(ticks), ticks, "A glider step is one to three clocks long.");
        return Run(() => AirRuntime.Simulate(player, clock, (uint)ticks, position, gliding && !seated && !dead, confirmed, prediction));
    }
}
