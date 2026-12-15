// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public sealed class ClrOptional : Mod
{
    public override void OnLoad() => Context.Libraries.Subscribe(Market.Api.Quoted, Observe);
    private void Observe(long value) => Log.Info($"Observed {value}");
#if OPTIONAL_CLR
    // Intentionally illegal. Even loading this mod with SampleLib.Api installed must fail.
    // No field, base type, exported signature or OnLoad mentions any type from that assembly.
    private static int OptionalCount() => SampleLib.Api.Greeters.All.Count;
#endif
}
