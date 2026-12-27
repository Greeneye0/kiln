// SPDX-License-Identifier: MIT
// The first combat events of a world (HURT, DAMAGED, DIED, DROPS) previously paid tens of milliseconds of first-time
// JIT compilation inside Combat.OnEvents on the server tick thread. Once the combat listener is registered (world start
// / first combat use), prepare Kiln.Combat's dispatch path, event constructors, Events.Post and already-subscribed
// combat event handler delegates asynchronously on the thread pool. Nothing of the game is touched and no handler runs.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static class CombatListenerWarmup
{
    private const BindingFlags DeclaredAll = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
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
    ];

    private static readonly Type[] CoreTypes =
    [
        typeof(Combat),
        typeof(CombatNative),
        typeof(DamageNative),
        typeof(DamageVector),
        typeof(DamageAmounts),
        typeof(HitMaterial),
        typeof(PlayerReviveWatch),
        typeof(DropsOpenGuard),
    ];

    private static int _started;
    private static int _handlersStarted;

    /// <summary>Core listener warm-up task; null until <see cref="StartOnce"/> runs.</summary>
    internal static Task? Started { get; private set; }

    /// <summary>Subscribed combat handler delegate warm-up task; null until <see cref="StartHandlersOnce"/> runs.</summary>
    internal static Task? HandlersStarted { get; private set; }

    /// <summary>Starts the one-time background JIT warm-up of Kiln.Combat's listener dispatch path.</summary>
    internal static void StartOnce()
    {
        if (Volatile.Read(ref _started) != 0) return;
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        Started = Task.Run(static () =>
        {
            try { WarmCore(); }
            catch (Exception) { }  // a failed warm-up only leaves the first event paying its own JIT
        });
    }

    /// <summary>Starts the one-time background JIT warm-up of currently subscribed combat event handler delegates.</summary>
    internal static void StartHandlersOnce()
    {
        if (Volatile.Read(ref _handlersStarted) != 0) return;
        if (Interlocked.Exchange(ref _handlersStarted, 1) != 0) return;
        HandlersStarted = Task.Run(static () =>
        {
            try { WarmHandlers(); }
            catch (Exception) { }
        });
    }

    /// <summary>Compiles Kiln.Combat's listener path, event constructors and Events.Post; returns (prepared, failed).</summary>
    internal static (int Prepared, int Failed) WarmCore()
    {
        int prepared = 0, failed = 0;
        foreach (var type in CoreTypes) CompileType(type, ref prepared, ref failed);
        foreach (var type in CombatEventTypes) CompileType(type, ref prepared, ref failed);

        // Warm Events.Post<T> (canonical __Canon shared across all reference-type KilnEvent subclasses) and
        // Events' non-generic dispatch helpers.
        foreach (var m in typeof(Events).GetMethods(DeclaredAll))
        {
            if (m.IsAbstract) continue;
            if (!m.ContainsGenericParameters)
            {
                if (m.Name is "HandlersFor" or "HandlersForLocked" or "RecordCall" or "RequireTickDispatch")
                    PrepareOne(m, ref prepared, ref failed);
                continue;
            }
            if (m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 &&
                (m.Name == nameof(Events.Post) || m.Name.Contains("Post", StringComparison.Ordinal)))
            {
                try
                {
                    var closed = m.MakeGenericMethod(typeof(EntityDeathEvent));
                    PrepareOne(closed, ref prepared, ref failed);
                }
                catch (Exception) { }
            }
        }
        return (prepared, failed);
    }

    /// <summary>Compiles currently subscribed combat event handler delegates without invoking them.</summary>
    internal static (int Prepared, int Failed) WarmHandlers()
    {
        int prepared = 0, failed = 0;
        var seen = new HashSet<MethodBase>();
        foreach (var eventType in CombatEventTypes)
        {
            if (eventType.IsAbstract) continue;
            foreach (var sub in Events.HandlersOf(eventType))
            {
                if (!sub.Active) continue;
                if (sub.Invoke?.Method is { } inv && seen.Add(inv)) PrepareOne(inv, ref prepared, ref failed);
                if (sub.Handler.Method is { } fn && seen.Add(fn)) PrepareOne(fn, ref prepared, ref failed);
            }
        }
        return (prepared, failed);
    }

    private static void CompileType(Type type, ref int prepared, ref int failed)
    {
        foreach (var ctor in type.GetConstructors(DeclaredAll))
            if (!ctor.ContainsGenericParameters)
                PrepareOne(ctor, ref prepared, ref failed);
        foreach (var method in type.GetMethods(DeclaredAll))
            if (!method.IsAbstract && !method.ContainsGenericParameters &&
                !method.IsDefined(typeof(UnmanagedCallersOnlyAttribute), inherit: false))
                PrepareOne(method, ref prepared, ref failed);
        foreach (var nested in type.GetNestedTypes(DeclaredAll))
            if (!nested.ContainsGenericParameters && !nested.IsEnum)
                CompileType(nested, ref prepared, ref failed);
    }

    private static void PrepareOne(MethodBase method, ref int prepared, ref int failed)
    {
        if (method.IsAbstract || method.ContainsGenericParameters) return;
        if ((method.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0) return;
        try
        {
            var instantiation = InstantiationOf(method);
            if (instantiation is { Length: > 0 })
                RuntimeHelpers.PrepareMethod(method.MethodHandle, instantiation);
            else
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
            prepared++;
        }
        catch (Exception)
        {
            failed++;
        }
    }

    private static RuntimeTypeHandle[]? InstantiationOf(MethodBase method)
    {
        var typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : Type.EmptyTypes;
        var methodArgs = method is MethodInfo { IsGenericMethod: true } mi ? mi.GetGenericArguments() : Type.EmptyTypes;
        if (typeArgs.Length == 0 && methodArgs.Length == 0) return null;
        var handles = new RuntimeTypeHandle[typeArgs.Length + methodArgs.Length];
        for (var i = 0; i < typeArgs.Length; i++) handles[i] = typeArgs[i].TypeHandle;
        for (var i = 0; i < methodArgs.Length; i++) handles[typeArgs.Length + i] = methodArgs[i].TypeHandle;
        return handles;
    }

    internal static void ResetForTest()
    {
        Interlocked.Exchange(ref _started, 0);
        Interlocked.Exchange(ref _handlersStarted, 0);
        Started = null;
        HandlersStarted = null;
    }
}
