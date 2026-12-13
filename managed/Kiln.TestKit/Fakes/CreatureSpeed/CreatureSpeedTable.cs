// SPDX-License-Identifier: MIT
// The fake kiln.combat.speed (native/core/abi/services/kiln_action_speed.h) under the real Kiln.Combat: its creature
// members (since 0.2.0-dev.33) answer from the harness's script; the players' eleven members are not modelled.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

/// <summary>Mirror of <c>kiln_action_speed.h</c>'s v1 table with the creature members appended, and the creature structs.
/// The players' members take untyped pointers (the kit does not model them).</summary>
internal static unsafe class CreatureSpeedAbi
{
    public const string Service = "kiln.combat.speed";
    public const uint Version = 1;
    public const string Capability = "combat.creature_speed";
    public const string ClientCapability = "combat.creature_speed.client";

    public const uint Authority = 1, Presentation = 2, Ledger = 4;  // KILN_CREATURE_SPEED_*
    public const int RowsMax = 1024, InstancesMax = 4096;
    public const int Busy = 103;  // KILN_ECS_ERR_BUSY

    [StructLayout(LayoutKind.Sequential)]
    public struct Rate
    {
        public uint Entity, Incarnation;
        public float Value;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Instance
    {
        public uint Entity, Sequence;
        public long TriggerTime;
        public float Rate;
        public uint LocalIncarnation;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Parts;
        public uint Rows, Attacks, Instances, Remote, Dropped, Reserved;
        public ulong AuthorityScaled, PresentationScaled, Kept, Gone, Busy, Full, Unmarked;
        public fixed byte Detail[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public uint Size, TableVersion;
        // ---- the players' members (not modelled: KILN_ERR_UNAVAILABLE) ----
        public delegate* unmanaged[Cdecl]<void*, void*, uint, int> SetRates;
        public delegate* unmanaged[Cdecl]<void*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<void*, uint, uint*, int> ItemKinds;
        public delegate* unmanaged[Cdecl]<void*, uint, int> SetItemKinds;
        public delegate* unmanaged[Cdecl]<void*, uint, int> SetClassRates;
        public delegate* unmanaged[Cdecl]<void*, uint, uint*, int> WeaponClasses;
        public delegate* unmanaged[Cdecl]<void*, uint, int> SetWeaponClasses;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, void*, int> ComboSpeed;
        public delegate* unmanaged[Cdecl]<uint, float*, uint*, float*, uint, int> SetRatesN;
        public delegate* unmanaged[Cdecl]<void*, uint, int> SetItemRates;
        public delegate* unmanaged[Cdecl]<void*, uint, uint*, uint*, int> RegistryItemRates;
        // ---- creature attack speed (since 0.2.0-dev.33) ----
        public delegate* unmanaged[Cdecl]<Rate*, uint, int> SetCreatureRates;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> CreatureIncarnation;
        public delegate* unmanaged[Cdecl]<Instance*, uint, uint*, int> CreatureInstances;
        public delegate* unmanaged[Cdecl]<Instance*, uint, int> SetRemoteCreatureInstances;
        public delegate* unmanaged[Cdecl]<Status*, int> CreatureStatus;
    }
}

/// <summary>The table's functions: they answer from the running harness's <see cref="CreatureSpeedFakeState"/>.</summary>
internal static unsafe class CreatureSpeedTable
{
    private static CreatureSpeedAbi.Table* _table;

    public static nint Create()
    {
        if (_table != null) return (nint)_table;
        var t = (CreatureSpeedAbi.Table*)NativeMemory.AllocZeroed((nuint)sizeof(CreatureSpeedAbi.Table));
        t->Size = (uint)sizeof(CreatureSpeedAbi.Table);
        t->TableVersion = CreatureSpeedAbi.Version;
        t->SetRates = &Off3;
        t->GetStatus = &Off1;
        t->ItemKinds = &Off3p;
        t->SetItemKinds = &Off2;
        t->SetClassRates = &Off2;
        t->WeaponClasses = &Off3p;
        t->SetWeaponClasses = &Off2;
        t->ComboSpeed = &OffCombo;
        t->SetRatesN = &OffN;
        t->SetItemRates = &Off2;
        t->RegistryItemRates = &Off4;
        t->SetCreatureRates = &SetCreatureRates;
        t->CreatureIncarnation = &CreatureIncarnation;
        t->CreatureInstances = &CreatureInstances;
        t->SetRemoteCreatureInstances = &SetRemote;
        t->CreatureStatus = &CreatureStatus;
        _table = t;
        return (nint)t;
    }

    // ---- the players' members: not modelled ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int Off1(void* a) => FakeTables.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int Off2(void* a, uint n) => FakeTables.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int Off3(void* a, void* b, uint n) => FakeTables.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int Off3p(void* a, uint n, uint* c) => FakeTables.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int Off4(void* a, uint n, uint* c, uint* g) => FakeTables.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int OffCombo(uint a, uint* b, uint n, void* c) => FakeTables.Unavailable;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static int OffN(uint k, float* d, uint* e, float* r, uint n) => FakeTables.Unavailable;

    private static bool IsPlayer(uint entity) => entity is >= 1 and <= 1023;

    private static CreatureSpeedFakeState? State() =>
        FakeTables.Active(CreatureSpeedAbi.Service) is { } h ? KitFakes.State<CreatureSpeedFakeState>(h) : null;

    /// <summary>The parts a native service in this harness's process has: the authority with its server world's ledger
    /// (not on a joined client) unless the test switched <c>combat.creature_speed</c> off; a game client's presentation.</summary>
    internal static uint Parts(KilnHarness h)
    {
        uint parts = 0;
        var side = h.Options.Side;
        if (side != HarnessSide.JoinedClient && !FakeTables.Off(CreatureSpeedAbi.Capability))
            parts |= CreatureSpeedAbi.Authority | CreatureSpeedAbi.Ledger;
        if (side != HarnessSide.DedicatedServer && !FakeTables.Off(CreatureSpeedAbi.ClientCapability)) parts |= CreatureSpeedAbi.Presentation;
        return parts;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetCreatureRates(CreatureSpeedAbi.Rate* rows, uint count)
    {
        if ((count > 0 && rows == null) || count > CreatureSpeedAbi.RowsMax) return FakeTables.InvalidArgument;
        if (FakeTables.Active(CreatureSpeedAbi.Service) is not { } h) return FakeTables.Unavailable;
        var next = new Dictionary<uint, (uint, float)>();
        for (var i = 0; i < count; i++)
        {
            var r = rows[i];
            // as action_speed.cpp: no entity, a player, no body, bad arithmetic and a creature twice are refused whole
            if (r.Entity == 0 || IsPlayer(r.Entity) || r.Incarnation == 0 || !float.IsFinite(r.Value) || r.Value <= 0 || !next.TryAdd(r.Entity, (r.Incarnation, r.Value)))
                return FakeTables.InvalidArgument;
        }
        if (next.Values.Any(v => v.Item2 != 1.0f) && (Parts(h) & CreatureSpeedAbi.Authority) == 0) return FakeTables.Unavailable;
        var s = KitFakes.State<CreatureSpeedFakeState>(h);
        lock (s.Lock)
        {
            s.Rows.Clear();
            foreach (var (e, v) in next)
                if (v.Item2 != 1.0f)
                    s.Rows[e] = v;
            s.Pushes++;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CreatureIncarnation(uint entity, uint* incarnation)
    {
        if (incarnation == null) return FakeTables.InvalidArgument;
        *incarnation = 0;
        if (entity == 0 || IsPlayer(entity)) return FakeTables.InvalidArgument;
        if (FakeTables.Active(CreatureSpeedAbi.Service) is not { } h || (Parts(h) & CreatureSpeedAbi.Ledger) == 0) return FakeTables.Unavailable;
        var s = KitFakes.State<CreatureSpeedFakeState>(h);
        lock (s.Lock)
        {
            if (s.Busy) return CreatureSpeedAbi.Busy;
            if (!s.Bodies.TryGetValue(entity, out var inc)) return FakeTables.NotFound;
            *incarnation = inc;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CreatureInstances(CreatureSpeedAbi.Instance* out_, uint capacity, uint* count)
    {
        if (count == null || (capacity > 0 && out_ == null)) return FakeTables.InvalidArgument;
        *count = 0;
        if (State() is not { } s) return FakeTables.Ok;
        lock (s.Lock)
        {
            var list = s.InstancesLocked();
            *count = (uint)list.Count;
            for (var i = 0; i < capacity && i < list.Count; i++) out_[i] = list[i];
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetRemote(CreatureSpeedAbi.Instance* rows, uint count)
    {
        if ((count > 0 && rows == null) || count > CreatureSpeedAbi.InstancesMax) return FakeTables.InvalidArgument;
        if (FakeTables.Active(CreatureSpeedAbi.Service) is not { } h || (count > 0 && (Parts(h) & CreatureSpeedAbi.Presentation) == 0)) return FakeTables.Unavailable;
        var s = KitFakes.State<CreatureSpeedFakeState>(h);
        lock (s.Lock)
        {
            s.Remote.Clear();
            for (var i = 0; i < count; i++)
                if (rows[i].Entity != 0 && rows[i].Sequence != 0 && float.IsFinite(rows[i].Rate) && rows[i].Rate > 0 && rows[i].Rate != 1.0f)
                    s.Remote.Add(rows[i]);
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CreatureStatus(CreatureSpeedAbi.Status* status)
    {
        if (status == null || status->Size < (uint)sizeof(CreatureSpeedAbi.Status)) return FakeTables.InvalidArgument;
        var size = status->Size;
        *status = default;
        status->Size = size;
        if (FakeTables.Active(CreatureSpeedAbi.Service) is not { } h) return FakeTables.Ok;  // no harness: no part
        status->Parts = Parts(h);
        var s = KitFakes.State<CreatureSpeedFakeState>(h);
        lock (s.Lock)
        {
            status->Rows = (uint)s.Rows.Count;
            status->Instances = (uint)s.InstancesLocked().Count;
            status->Remote = (uint)s.Remote.Count;
        }
        if (h.Options.Side == HarnessSide.JoinedClient)
        {
            var text = "a joined client: no server world runs here (the server scales creature attacks)"u8;
            for (var i = 0; i < text.Length; i++) status->Detail[i] = text[i];
        }
        return FakeTables.Ok;
    }
}
