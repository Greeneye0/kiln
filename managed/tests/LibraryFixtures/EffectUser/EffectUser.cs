// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace LibraryFixtures;

// Uses the library's effect through the contract, and four of Kiln's services beside it.
public sealed class EffectUser : Mod
{
    private LibraryBinding<(string effect, float x, float y, float z, string look), bool> _play;
    private bool _asked;

    public override void OnLoad()
    {
        _play = Context.Libraries.Bind(Sparks.Api.Play);
        Log.Info($"hooks here: {Hooks.Available}, the library's own effect is {VfxId.Named("sparks", "burst").Guid}");
        Context.Tick.Pre += OnTick;
    }

    private void OnTick(in TickInfo tick)
    {
        if (_asked) return;
        _asked = true;
        var at = new WorldPosition(1, 2, 3);
        var reply = _play.TryCall(Context.Libraries.World, ("burst", (float)at.X, (float)at.Y, (float)at.Z, "tint=#40a0ff size=2"));
        Log.Info(reply.Succeeded ? $"asked, {reply.Value}, players {(Players.Source == PlayerSource.None ? 0 : Players.Count)}" : $"cannot ask: {reply.Reason}");
    }
}
