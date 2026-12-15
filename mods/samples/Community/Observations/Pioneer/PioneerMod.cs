// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class PioneerMod : Mod
{
    public override void OnLoad() => Log.Info($"Pioneer declares {Pioneer.Api.Leave.Id}");
}
