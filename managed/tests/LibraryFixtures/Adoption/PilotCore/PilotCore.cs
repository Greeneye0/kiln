// SPDX-License-Identifier: MIT
using Kiln;

// A deliberate smaller feature set. This version no longer needs the
// provider's gate list, any observer, a contract reference or advanced access.
public sealed class PilotCore : Mod
{
    public override void OnLoad() => Context.Tick.Pre += Inspect;

    private void Inspect(in TickInfo tick) =>
        Log.Info($"Core capabilities {Capabilities.Is("fixture.ferry")}/{Capabilities.Is("no.such.feature")}");
}
