// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Run one 60 Hz glider step against the server's air currents. Supply the position before collision,
    /// repeat a clock to replay it, or mark it as prediction to compare both sides. Confirmation belongs to the
    /// connection. The fake returns the contribution and leaves the player's test position alone. Since 1.0.</summary>
    public AirReading AirStep(EntityId player, uint clock, WorldPosition position, bool gliding = true,
        bool seated = false, bool dead = false, bool confirmed = true, bool prediction = false) =>
        Run(() => AirRuntime.Simulate(player, clock, position, gliding && !seated && !dead, confirmed, prediction));
}
