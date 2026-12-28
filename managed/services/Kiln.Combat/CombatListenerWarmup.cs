// SPDX-License-Identifier: MIT
// Once there is combat interest, prepare only Kiln's dispatch code. The worker must never enter the
// subscription registry, inherit a mod's execution context or keep a collectible handler alive.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

internal static class CombatListenerWarmup
{
    private const BindingFlags StaticMethods = BindingFlags.DeclaredOnly | BindingFlags.Static |
                                               BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type[] CombatEventTypes =
    [
        typeof(PendingHitEvent),
        typeof(EntityHurtEvent),
        typeof(EntityHealEvent),
        typeof(EntityKnockbackEvent),
        typeof(EntityFallEvent),
        typeof(EntityDamagedEvent),
        typeof(EntityDeathEvent),
        typeof(PlayerRespawnEvent),
        typeof(PlayerDownedEvent),
        typeof(PlayerRevivedEvent),
        typeof(PlayerGaveUpEvent),
        typeof(EntityDropsEvent),
        typeof(HitBlockedEvent),
        typeof(AttackParriedEvent),
    ];

    private static int _started;
    internal static Task<(int Prepared, int Failed)>? Started { get; private set; }

    internal static void StartOnce()
    {
        if (Volatile.Read(ref _started) != 0 || Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            if (ExecutionContext.IsFlowSuppressed())
                Started = Task.Run(WarmCore);
            else
                using (ExecutionContext.SuppressFlow()) Started = Task.Run(WarmCore);
        }
        catch (Exception) { } // a scheduling failure must never change the interest returned by OnEvents
    }

    internal static IEnumerable<MethodBase> Targets()
    {
        foreach (var name in new[] { "DispatchBatch", "NameWhoStruck", "Dispatch" })
            yield return typeof(Combat).GetMethod(name, StaticMethods)!;
        yield return typeof(DamageNative).GetMethod(nameof(DamageNative.Parts), StaticMethods)!;
        foreach (var type in CombatEventTypes)
            foreach (var ctor in type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic))
                if (ctor.GetParameters() is [{ ParameterType: var first }, ..] && first == typeof(CombatNative.Event).MakeByRefType())
                    yield return ctor;

        foreach (var name in new[] { "HandlersFor", "HandlersForLocked", "RecordCall", "RequireTickDispatch" })
            yield return typeof(Events).GetMethod(name, StaticMethods)!;
        yield return typeof(Events).GetMethod(nameof(Events.Post), StaticMethods)!.MakeGenericMethod(typeof(EntityDeathEvent));
    }

    internal static (int Prepared, int Failed) WarmCore()
    {
        int prepared = 0, failed = 0;
        try
        {
            foreach (var method in Targets())
            {
                try
                {
                    if (method.IsGenericMethod)
                        RuntimeHelpers.PrepareMethod(method.MethodHandle, [typeof(EntityDeathEvent).TypeHandle]);
                    else
                        RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    prepared++;
                }
                catch (Exception) { failed++; }
            }
        }
        catch (Exception) { failed++; } // metadata or JIT unavailable leaves the first event to compile normally
        return (prepared, failed);
    }

    internal static void ResetForTest()
    {
        Started = null;
        Interlocked.Exchange(ref _started, 0);
    }
}
