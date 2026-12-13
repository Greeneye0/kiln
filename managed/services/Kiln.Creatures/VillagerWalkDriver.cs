// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Withdrawable worker destinations and read-only checks for a fighter's existing return.</summary>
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
                t->AiSwitchGet != null;
        }
    }

    internal static WorldPosition Post(VillagerWalk walk) => walk.Order is VillagerFightOrder.Hold h
        ? h.Post : ((VillagerFightOrder.Watch)walk.Order!).Post;

    internal static bool CanSteer(VillagerWalk walk)
    {
        var e = walk.Villager.Entity;
        if (!FighterHere || !Villagers.Holds.SkipsWorker(e) || Guarding.Orders.ContainsKey(e)) return false;
        var c = new CreatureRef(e, GameVillagerCombat.Owner);
        return c.Inspect() is { HasAi: true, Dead: false } i && i.Target.IsNone && c.AiEnabled && i.Home.DistanceTo(Post(walk)) <= 0.05 &&
            AllowsReturn(i.State, i.Guard, (i.TemplateFeatures | i.EnabledFeatures) & ~i.DisabledFeatures);
    }

    internal static bool AllowsReturn(EnemyState state, EntityId guard, EnemyFeatures features)
    {
        const EnemyFeatures required = EnemyFeatures.Move | EnemyFeatures.ReturnHome;
        // These are the only states where the native update can consume a return.
        return state is (EnemyState.Idle or EnemyState.WaitAtHome or EnemyState.ReturnHome) &&
            guard.IsNone && (features & required) == required;
    }
}
