// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.Contracts;

public abstract class ModBase<T> : Mod { }

public abstract class OptionalBase : ModBase<int>
{
#if ASYNC_LOAD
    public override async void OnLoad()
    {
        Context.Libraries.Subscribe(Market.Api.Quoted, Observe);
        await Task.Yield();
        Log.Info("Setup returned before the final check");
    }
#else
    public override void OnLoad() => Context.Libraries.Subscribe(Market.Api.Quoted, Observe);
#endif
#if ASYNC_UNLOAD
    public override async void OnUnload() => await Task.Yield();
#endif
    private void Observe(long value) => Log.Info($"Observed {value}");
}

public sealed class ClrOptional : OptionalBase
{
#if OPTIONAL_CLR
    // Intentionally illegal. Even loading this mod with SampleLib.Api installed must fail.
    // No field, base type, exported signature or OnLoad mentions any type from that assembly.
    private static int OptionalCount() => SampleLib.Api.Greeters.All.Count;
#endif
}

// Even a matching override name in an unrelated hierarchy has no mod lifecycle role.
internal abstract class Control { public abstract void OnLoad(); }
internal sealed class Unrelated : Control { public override async void OnLoad() => await Task.Yield(); }
