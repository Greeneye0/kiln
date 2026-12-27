// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sessions = Kiln.Client.Sessions;

namespace Kiln.TestKit;

internal sealed class FakeMenu
{
    internal WorldAccess? Access, LastAccess;
    internal ushort World, Character;
    internal WorldMode Mode;
    internal readonly Dictionary<ulong, MenuResult> Results = [];
    internal (ulong Owner, ushort World, ushort Character, WorldMode Mode, WorldAccess? Wish) Pending;
}

public sealed partial class KilnHarness
{
    /// <summary>Show a simulated main menu with this player's Session Mode. Valid starts finish at the
    /// next step. Changing the choice while a hosted start waits interrupts it. Since 1.0.</summary>
    public void SetMenuAccess(WorldAccess access)
    {
        if (!Enum.IsDefined(access)) throw new ArgumentOutOfRangeException(nameof(access));
        var s = KitFakes.State<FakeMenu>(this);
        lock (s)
        {
            if (s.Pending.Owner != 0 && s.Pending.Mode == WorldMode.Hosted && s.Access != access)
            {
                s.Results[s.Pending.Owner] = MenuResult.SelectionChanged;
                s.Pending = default;
            }
            s.Access = access;
        }
    }

    internal bool MenuOwnerGone(ulong owner)
    {
        lock (_host.Revoked) return _host.Revoked.Contains(owner);
    }
}

internal sealed unsafe class MenuSessionsFake : IKitFake
{
    private const string Name = "kiln.ui.sessions";
    public string Service => Name;
    public void Register()
    {
        var t = (Sessions.Table*)NativeMemory.AllocZeroed((nuint)sizeof(Sessions.Table));
        t->Header = new() { Size = (uint)sizeof(Sessions.Table), Version = 1 };
        t->Read = &Read;
        t->StartWithAccess = &StartWorld;
        t->Cancel = &Cancel;
        KitBackend.Instance.RegisterTable(Name, (nint)t);
    }
    public void Start(KilnHarness harness) { }
    public void End(KilnHarness harness) { }
    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new("Main menu hosting (since 1.0)",
        CoverageKind.RecordingFake, [Name], "SetMenuAccess models the player's setting, pending starts, cancellation and successful history. No save list, menu drawing, server joins or game errors."));
    public void BeforeStep(KilnHarness harness, ulong step)
    {
        var s = KitFakes.State<FakeMenu>(harness);
        lock (s)
        {
            var p = s.Pending;
            if (p.Owner == 0) return;
            s.Pending = default;
            if (harness.MenuOwnerGone(p.Owner)) return;
            if (p.Mode == WorldMode.Hosted)
                s.LastAccess = s.Access = p.Wish ?? (s.Access == WorldAccess.Offline ? WorldAccess.Friends : s.Access);
            (s.World, s.Character, s.Mode) = (p.World, p.Character, p.Mode);
            s.Results[p.Owner] = MenuResult.Started;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong owner, void* output)
    {
        var state = (Sessions.State*)output;
        if (state == null || state->Size < sizeof(Sessions.State)) return FakeTables.InvalidArgument;
        if (FakeTables.Active(Name) is not { } h) return FakeTables.Unavailable;
        var s = KitFakes.State<FakeMenu>(h);
        lock (s)
        {
            if (s.Access is not { } current) return FakeTables.Unavailable;
            state->Ready = (byte)(s.Pending.Owner == 0 ? 1 : 0);
            state->Busy = (byte)(1 - state->Ready);
            state->Access = (byte)current;
            state->LastAccess = s.LastAccess is { } last ? (byte)last : byte.MaxValue;
            state->World = s.World;
            state->Character = s.Character;
            state->Mode = (byte)s.Mode;
            state->Result = (byte)s.Results.GetValueOrDefault(owner, MenuResult.Idle);
            return FakeTables.Ok;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StartWorld(ulong owner, ushort world, ushort character, byte mode, byte access)
    {
        if (FakeTables.Active(Name) is not { } h) return (uint)MenuResult.Unavailable;
        var s = KitFakes.State<FakeMenu>(h);
        lock (s)
        {
            if (!s.Access.HasValue) return (uint)MenuResult.Unavailable;
            if (world >= 512 || character >= 512 || (world & 255) is < 1 or > 10 ||
                (character & 255) is < 1 or > 16) return (uint)MenuResult.Invalid;
            if (s.Pending.Owner != 0) return (uint)MenuResult.Busy;
            s.Pending = (owner, world, character, (WorldMode)mode, access == byte.MaxValue ? null : (WorldAccess)access);
            return (uint)(s.Results[owner] = MenuResult.Pending);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Cancel(ulong owner)
    {
        if (FakeTables.Active(Name) is not { } h) return (uint)MenuResult.Unavailable;
        var s = KitFakes.State<FakeMenu>(h);
        lock (s)
        {
            if (s.Pending.Owner != owner || owner == 0) return (uint)MenuResult.TooLate;
            s.Pending = default;
            return (uint)(s.Results[owner] = MenuResult.Cancelled);
        }
    }
}
