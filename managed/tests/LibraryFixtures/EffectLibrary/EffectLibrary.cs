// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace LibraryFixtures;

// A library of effects with a contract: its own entry assembly uses Kiln.Vfx and Kiln.World like any mod.
public sealed class EffectLibrary : Mod
{
    public override void OnLoad() => Context.Libraries.Provide(Sparks.Api.Play, Play);

    private LibraryAnswer<bool> Play((string effect, float x, float y, float z, string look) ask)
    {
        var played = Vfx.PlayAt(VfxId.Named(Context, ask.effect), new WorldPosition(ask.x, ask.y, ask.z), radius: 50);
        Log.Info($"played {ask.effect} with '{ask.look}', {(played.IsNone ? "nobody near" : "relayed")}");
        return LibraryAnswer<bool>.Accept(true);
    }
}
