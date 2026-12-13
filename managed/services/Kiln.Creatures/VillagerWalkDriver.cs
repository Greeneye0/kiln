// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Withdrawable worker and fighter movement. Workers use a registered owner. Fighter layers and
/// returns use a unique key so releasing one walk can never remove the underlying order.</summary>
internal static unsafe class VillagerWalkDriver
{
    private static ulong _serviceOwner;

    private static VillagerAnimStateNative.Table* Worker
    {
        get
        {
            var t = (VillagerAnimStateNative.Table*)CreaturesNative.T;
            return t != null && t->Base.Header.Size >= (uint)(sizeof(CreaturesNative.Table) + 7 * sizeof(nint)) &&
                t->NpcGoTo != null && t->NpcGoToDrop != null ? t : null;
        }
    }

    internal static bool WorkerHere
    {
        get
        {
            var t = CreaturesNative.T;
            return Worker != null &&
                t->SendNpcCommand != null && t->AiGet != null && t->AiSet != null && t->ReleaseOwner != null;
        }
    }

    internal static void QueueWorker(VillagerWalk walk, WorldPosition to)
    {
        var t = Worker;
        if (t == null) throw new NotSupportedException("the worker movement queue is unavailable");
        // motion.cpp validates a real registry owner and the live entity at emission. AI layer
        // names are not registered owners. The service needs at most one owner for its own walks.
        var owner = walk.Mod?.Owner ?? (_serviceOwner != 0 ? _serviceOwner : _serviceOwner = Backend.Current.OwnerCreate("kiln.creatures.walk"));
        var point = new CreaturesNative.Vec3 { X = to.X, Y = to.Y, Z = to.Z };
        Creatures.Check(t->NpcGoTo(owner, walk.Villager.Entity.Value, point), "WalkTo worker queue");
        walk.WorkerOwner = owner;
    }

    internal static bool WithdrawWorker(VillagerWalk walk)
    {
        if (walk.WorkerOwner == 0) return false;
        var t = Worker;
        if (t == null) throw new NotSupportedException("the worker movement queue is unavailable");
        int rc = t->NpcGoToDrop(walk.WorkerOwner, walk.Villager.Entity.Value);
        if (rc == CreaturesNative.NotFound) return false; // already emitted or retired
        Creatures.Check(rc, "WalkTo worker withdrawal");
        return true;
    }

    internal static bool FighterHere
    {
        get
        {
            var t = CreaturesNative.T;
            return VillagerPostNative.Here && t != null && t->Inspect != null && t->TemplateGet != null &&
                t->AiSwitchGet != null && t->Get != null && t->Set != null && t->AiSet != null && t->ReleaseOwner != null;
        }
    }

    private static WorldPosition Post(VillagerWalk walk) => walk.Order is VillagerFightOrder.Hold h
        ? h.Post : ((VillagerFightOrder.Watch)walk.Order!).Post;

    private static bool ExpectedHome(VillagerWalk walk, WorldPosition home) =>
        home.DistanceTo(Post(walk)) <= 0.05 || (walk.Sent && home.DistanceTo(walk.Target) <= 0.05);

    internal static bool CanSteer(VillagerWalk walk)
    {
        var e = walk.Villager.Entity;
        if (!FighterHere || !Villagers.Holds.SkipsWorker(e) || Guarding.Orders.ContainsKey(e)) return false;
        var c = new CreatureRef(e, GameVillagerCombat.Owner);
        return c.Inspect() is { HasAi: true, Dead: false } i && i.Target.IsNone && c.AiEnabled && ExpectedHome(walk, i.Home) &&
            AllowsReturn(i.State, i.Guard, (i.TemplateFeatures | i.EnabledFeatures) & ~i.DisabledFeatures);
    }

    internal static bool AllowsReturn(EnemyState state, EntityId guard, EnemyFeatures features)
    {
        const EnemyFeatures required = EnemyFeatures.Move | EnemyFeatures.ReturnHome;
        // These are the only states where the native update can consume a return.
        // Queuing behind another task would let it start later without a fresh decision.
        return state is (EnemyState.Idle or EnemyState.WaitAtHome or EnemyState.ReturnHome) &&
            guard.IsNone && (features & required) == required;
    }

    internal static bool Queue(VillagerWalk walk)
    {
        var e = walk.Villager.Entity;
        var owner = walk.NativeOwner.Native;
        var t = CreaturesNative.T;
        if (!FighterHere) return false;
        if (!walk.Sent)
        {
            // Put the current home on the stack unchanged. ReturnHome subsequently writes the destination
            // directly to the component. Popping this layer restores the winning order, even during combat.
            var home = new CreaturesNative.Value();
            if (t->Get(e.Value, CreaturesNative.Home, 0, &home) != CreaturesNative.Ok ||
                !ExpectedHome(walk, new WorldPosition(home.Vec.X, home.Vec.Y, home.Vec.Z)) ||
                t->Set(owner, e.Value, CreaturesNative.Home, 0, &home) != CreaturesNative.Ok) return false;
            // ReturnHome copies the template radius every update. Leave room for the grid endpoint
            // to differ from the requested position. The final decision always uses real 3D distance.
            var component = new CreaturesNative.Utf8("Enemy01BehaviorState");
            var path = new CreaturesNative.Utf8("homeZoneSetup.radius");
            var radius = Math.Min(GameVillagerCombat.PostArriveRadius, walk.ArriveRadius * 0.75);
            var value = new CreaturesNative.Utf8(radius.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            fixed (byte* a = component.Bytes)
            fixed (byte* b = path.Bytes)
            fixed (byte* v = value.Bytes)
                if (t->AiSet(owner, e.Value, component.Str(a), path.Str(b), value.Str(v)) != CreaturesNative.Ok) return false;
        }
        return VillagerPostNative.ReturnToPost(owner, e, walk.Target);
    }

    internal static bool ShouldStop(EnemyState state, WorldPosition home, WorldPosition target, WorldPosition post) =>
        state == EnemyState.ReturnHome && home.DistanceTo(target) <= 0.05 && home.DistanceTo(post) > 0.05;

    internal static void Release(VillagerWalk walk, bool sameOrder)
    {
        var t = CreaturesNative.T;
        if (t == null || t->ReleaseOwner == null) return;
        var owner = walk.NativeOwner.Native;
        try
        {
            // A null post ends ANY return toward the current home, including the game's own walk after a fight.
            // Only stop our active destination. A pending request only needs ReleaseOwner.
            var e = walk.Villager.Entity;
            if (sameOrder && walk.Sent && FighterHere && new CreatureRef(e, walk.NativeOwner).Inspect() is { } info &&
                ShouldStop(info.State, info.Home, walk.Target, Post(walk)))
                VillagerPostNative.Clear(owner, e);
        }
        finally { t->ReleaseOwner(owner); }
    }
}
