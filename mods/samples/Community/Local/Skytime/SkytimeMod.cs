// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

namespace Community;

public sealed class SkytimeMod : Mod
{
    public override void OnLoad() => Log.Info($"Declared {Skytime.Api.Sample.Id}");
}
