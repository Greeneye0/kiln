// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class VoyagerMod : Mod
{
    // The host verifies this package's descriptor. No imperative install and no private symbol lookup.
    public override void OnLoad() => Log.Info($"Voyager declares {Voyager.Api.Depart.Id}");
}
