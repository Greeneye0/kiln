// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class BarometerMod : Mod
{
    public override void OnLoad() => Log.Info($"Declared {Barometer.Api.Reading.Id}");
}
