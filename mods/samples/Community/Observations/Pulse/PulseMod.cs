// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class PulseMod : Mod
{
    public override void OnLoad()
    {
        var observer = Context.Libraries.Observe(Pioneer.Api.Leave, Seen, priority: 20);
        Log.Info($"Pulse setup {observer.Readiness.State}");
    }

    private void Seen(uint destination) => Log.Info($"Pulse departure {destination}");
}
