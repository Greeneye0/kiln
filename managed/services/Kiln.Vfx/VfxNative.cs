// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_vfx.h (kiln.vfx v1). Layouts are checked by size at run time; the members appended
// in 0.2.0-dev.29 (the resource budget), 0.2.0-dev.32.12 (move) and 0.2.0-dev.33.28 (get_param, get_block) each by the header's size before
// they are called. KilnVfxInfo's 1.0 tail is read only when info() answers the whole size.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe partial class VfxNative
{
    public const string Name = "kiln.vfx";
    public const uint Version = 1;

    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5;

    // KilnVfxPlay.flags
    public const uint At = 1, On = 2, Verify = 4, TestFx = 8, TestCreate = 16, WaitGuid = 32;

    // KilnVfxStatus.flags
    public const uint HasGuard = 1, HasPlay = 2, Controller = 4, SystemReady = 8, Sim = 16, HasMove = 32, HasStrictAttach = 64;

    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3
    {
        public double X, Y, Z;
        public Vec3(WorldPosition p) => (X, Y, Z) = (p.X, p.Y, p.Z);
        public readonly WorldPosition ToPosition() => new(X, Y, Z);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Play
    {
        public uint Size, Flags;
        public fixed byte Vfx[16];
        public Vec3 Position;
        public fixed float Rotation[4];
        public float Scale;
        public uint Entity, Slot;
        public fixed float Local[3];
        public fixed float World[3];
        public fixed float OffsetRotation[4];
        public float VerifyRadius;
        public long LifetimeNs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public uint Size, State, Reason, Flags, FxHandle, Instance, Thread, Entity;
        public ulong QueuedMs, StartedMs, EndedMs;
        public Vec3 Position;
        public long LifetimeNs;
        // since 1.0 (KILN_VFX_INFO_V1_SIZE is 88): the play's own values, written only when Size covers them
        public uint PlayFlags, Slot;
        public fixed float Rotation[4];
        public float Scale;
        public fixed float Local[3];
        public fixed float World[3];
        public fixed float OffsetRotation[4];
        public uint Pad;
    }

    /// <summary>KILN_VFX_INFO_V1_SIZE: the info struct before 1.0's tail; kiln.vfx answers any size from it up.</summary>
    public const int InfoV1Size = 88;

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, Flags, Registered, MapCapacity, Thread, Live;
        public ulong Played, Failed, Refused, Updates, Controller;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, Play*, uint> Play;
        public delegate* unmanaged[Cdecl]<uint, int, int> Stop;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, void*, nuint, int> SetParam;
        public delegate* unmanaged[Cdecl]<uint, uint> State;
        public delegate* unmanaged[Cdecl]<uint, Info*, int> GetInfo;
        public delegate* unmanaged[Cdecl]<ulong, int, uint> StopOwner;
        public delegate* unmanaged[Cdecl]<byte*, int> IsRegistered;
        public delegate* unmanaged[Cdecl]<byte*, int> Preload;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> StatusJson;
        public delegate* unmanaged[Cdecl]<ulong, GameDataMirror.Str, byte*, nuint, nuint*, int> DefineJson;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> BuildStatus;
        public delegate* unmanaged[Cdecl]<uint, byte*, int> BindGuid;
    }

    /// <summary>The table with the members appended in 0.2.0-dev.29 (kiln_vfx.h: resource_budget, define_vfx_result,
    /// vfx_registration). <see cref="Table"/> stays the v1 prefix every kiln.vfx has; each member is used only when the
    /// header's size covers it (<see cref="Has"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BudgetTable
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<KilnCapacityInfo*, int> ResourceBudget;
        public delegate* unmanaged[Cdecl]<ulong, GameDataMirror.Str, GameDataMirror.Str, uint, KilnDefinitionReply*, byte*, nuint, nuint*, int> DefineVfxResult;
        public delegate* unmanaged[Cdecl]<ulong, byte*, KilnDefinitionReply*, byte*, nuint, nuint*, int> VfxRegistration;
    }

    /// <summary>The table with move, appended in 0.2.0-dev.32.12 (kiln_vfx.h), used only when the header's size covers it
    /// (<see cref="MoveFn"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MoveTable
    {
        public BudgetTable Budget;
        public delegate* unmanaged[Cdecl]<uint, Vec3*, float*, int> Move;
    }

    /// <summary>kiln.vfx's move (since 0.2.0-dev.32.12), or null: no kiln.vfx here, or one older than that.</summary>
    public static delegate* unmanaged[Cdecl]<uint, Vec3*, float*, int> MoveFn
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)((int)Marshal.OffsetOf<MoveTable>(nameof(MoveTable.Move)) + sizeof(nint))) return null;
            return ((MoveTable*)t)->Move;
        }
    }

    /// <summary>The table with the parameter reads, appended in 0.2.0-dev.33.28 (kiln_vfx.h: get_param, get_block), each used only when the
    /// header's size covers it (<see cref="GetParamFn"/>, <see cref="GetBlockFn"/>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ReadTable
    {
        public MoveTable Move;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, void*, nuint, int> GetParam;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> GetBlock;
    }

    /// <summary>kiln.vfx's get_param (since 0.2.0-dev.33.28), or null: no kiln.vfx here, or one older than that.</summary>
    public static delegate* unmanaged[Cdecl]<uint, uint, uint, void*, nuint, int> GetParamFn
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)((int)Marshal.OffsetOf<ReadTable>(nameof(ReadTable.GetParam)) + sizeof(nint))) return null;
            return ((ReadTable*)t)->GetParam;
        }
    }

    /// <summary>kiln.vfx's get_block (since 0.2.0-dev.33.28), or null: no kiln.vfx here, or one older than that.</summary>
    public static delegate* unmanaged[Cdecl]<uint, uint*, int> GetBlockFn
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)((int)Marshal.OffsetOf<ReadTable>(nameof(ReadTable.GetBlock)) + sizeof(nint))) return null;
            return ((ReadTable*)t)->GetBlock;
        }
    }

    /// <summary>KilnVfxUsage (since 0.2.0-dev.33.28).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Pools
    {
        public uint Size, Effects, EffectsMax, EffectsPeak, Instances, InstancesMax, InstancesPeak, Simulating, SimulatingMax,
            SimulatingPeak;
    }

    /// <summary>The table with usage, appended in 0.2.0-dev.33.28 (kiln_vfx.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UsageTable
    {
        public ReadTable Read;
        public delegate* unmanaged[Cdecl]<Pools*, int> GetUsage;
    }

    /// <summary>kiln.vfx's usage, or null: no kiln.vfx here, or one older than that.</summary>
    public static delegate* unmanaged[Cdecl]<Pools*, int> UsageFn
    {
        get
        {
            var t = T;
            if (t == null || t->Header.Size < (uint)((int)Marshal.OffsetOf<UsageTable>(nameof(UsageTable.GetUsage)) + sizeof(nint))) return null;
            return ((UsageTable*)t)->GetUsage;
        }
    }

    /// <summary>The most bytes a define or receipt report takes (the native side asks for this much before it does anything).</summary>
    public const int AnswerReport = 4096;

    /// <summary>The members of the resource budget, by their offset in <see cref="BudgetTable"/>.</summary>
    public enum Member { ResourceBudget, DefineVfxResult, VfxRegistration }

    /// <summary>The table, when its header covers <paramref name="member"/> (kiln.vfx since 0.2.0-dev.29); else null.</summary>
    public static BudgetTable* Has(Member member)
    {
        var t = T;
        if (t == null) return null;
        var end = member switch
        {
            Member.ResourceBudget => (int)Marshal.OffsetOf<BudgetTable>(nameof(BudgetTable.ResourceBudget)),
            Member.DefineVfxResult => (int)Marshal.OffsetOf<BudgetTable>(nameof(BudgetTable.DefineVfxResult)),
            _ => (int)Marshal.OffsetOf<BudgetTable>(nameof(BudgetTable.VfxRegistration)),
        } + sizeof(nint);
        var b = (BudgetTable*)t;
        if (t->Header.Size < (uint)end) return null;
        var fn = member switch
        {
            Member.ResourceBudget => (nint)b->ResourceBudget,
            Member.DefineVfxResult => (nint)b->DefineVfxResult,
            _ => (nint)b->VfxRegistration,
        };
        return fn == 0 ? null : b;
    }

    private static Table* _table;
    private static int _looked;  // 0 not yet, 1 looked up

    /// <summary>The kiln.vfx table, or null (dedicated server, unsupported build, kiln-vfx.dll missing or switched off).</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            if (Volatile.Read(ref _looked) != 0) return null;
            _table = Services.Get<Table>(Name, Version);
            Volatile.Write(ref _looked, 1);
            return _table;
        }
    }

    static VfxNative()
    {
        // fail loudly in development when the mirror drifts from the C header
        global::System.Diagnostics.Debug.Assert(sizeof(Play) == 128 && sizeof(Info) == 160 && sizeof(Status) == 64 && sizeof(Table) == 112 &&
                                                sizeof(BudgetTable) == 136 && sizeof(MoveTable) == 144 && sizeof(ReadTable) == 160);
    }

    /// <summary>The builder's answer to a definition from code (docs/kiln/services/vfx-cook.md), or null when kiln.vfx isn't here.</summary>
    public static string? DefineJson(string json, ulong owner)
    {
        var t = T;
        if (t == null) return Baking ? Record(json) : null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        fixed (byte* p = bytes)
        {
            var text = new GameDataMirror.Str { Ptr = p, Len = (nuint)bytes.Length };
            return Text((b, cap, n) => t->DefineJson(owner, text, b, cap, n));
        }
    }

    /// <summary>What kiln.vfx built at start: the same report, for every mod. Null when kiln.vfx isn't here.</summary>
    public static string? BuildStatusJson()
    {
        var t = T;
        return t == null ? (Baking ? BakingStatus : null) : Text((b, cap, n) => t->BuildStatus(b, cap, n));
    }

    private delegate int Reader(byte* buffer, nuint capacity, nuint* length);

    // The buffer is grown once, to the length the call gave. Each of these reports even when the call refuses: the report says why.
    private static string? Text(Reader read)
    {
        var buf = new byte[64 * 1024];
        nuint n = 0;
        fixed (byte* b = buf) read(b, (nuint)buf.Length, &n);
        if ((int)n >= buf.Length)
        {
            buf = new byte[(int)n + 1];
            fixed (byte* b = buf) read(b, (nuint)buf.Length, &n);
        }
        return System.Text.Encoding.UTF8.GetString(buf, 0, Math.Min((int)n, buf.Length));
    }

    public static void WriteGuid(Guid g, byte* dst)
    {
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b);  // .NET order = the game's resource-id order
        for (var i = 0; i < 16; i++) dst[i] = b[i];
    }

    /// <summary>Sizes this build was compiled with, for the test mod: must equal the C header's 128, 160, 64, 112.</summary>
    public static (int Play, int Info, int Status, int Table) Sizes => (sizeof(Play), sizeof(Info), sizeof(Status), sizeof(Table));
}

/// <summary>Reads templates and sequences through kiln.gamedata's table. Read-only, and only the fields it needs. kiln.gamedata answers on
/// its world's thread and refuses others (<see cref="WrongThread"/>): the hosted server world's on a host, the client world's when joined.</summary>
internal static unsafe class GameDataMirror
{
    public const uint SectionTemplates = 1, SectionSequences = 3;  // Kiln.Content's GameDataSection

    [StructLayout(LayoutKind.Sequential)]
    public struct Str
    {
        public byte* Ptr;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Entry  // 56 bytes
    {
        public uint Size, Section, Id, Flags;
        public Str Name;
        public ulong Address;
        public fixed byte Guid[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Status;
        public delegate* unmanaged[Cdecl]<uint, uint> Count;
        public delegate* unmanaged[Cdecl]<uint, uint, Entry*, int> EntryAt;
        public delegate* unmanaged[Cdecl]<uint, Str, Entry*, int> Find;
        public delegate* unmanaged[Cdecl]<uint, uint, Str, void*, void*, int> Get;
        public delegate* unmanaged[Cdecl]<uint, uint, Str, byte*, nuint, nuint*, int> GetJson;
    }

    private static Table* _t;

    public const int WrongThread = 4;

    public static bool Available => (_t != null) || ((_t = Services.Get<Table>("kiln.gamedata", 1)) != null);

    /// <summary>The JSON of <paramref name="path"/> in entry <paramref name="key"/>, null when there is no such entry or path;
    /// <paramref name="rc"/> says which, or <see cref="WrongThread"/>.</summary>
    public static string? Read(uint section, string key, string path, out int rc)
    {
        rc = 0;
        if (!Available) return null;
        var keyBytes = System.Text.Encoding.UTF8.GetBytes(key);
        var pathBytes = System.Text.Encoding.UTF8.GetBytes(path);
        fixed (byte* k = keyBytes, p = pathBytes)
        {
            Entry e = default;
            e.Size = (uint)sizeof(Entry);
            rc = _t->Find(section, new Str { Ptr = k, Len = (nuint)keyBytes.Length }, &e);
            if (rc != 0) return null;
            var buf = new byte[16384];
            nuint n = 0;
            fixed (byte* b = buf)
            {
                rc = _t->GetJson(section, e.Id, new Str { Ptr = p, Len = (nuint)pathBytes.Length }, b, (nuint)buf.Length, &n);
                return rc == 0 ? System.Text.Encoding.UTF8.GetString(buf, 0, (int)n) : null;
            }
        }
    }
}
