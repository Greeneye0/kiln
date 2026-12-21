// SPDX-License-Identifier: MIT
// ClientSkills.Unlock / Unlearn / ResetAll (since 0.2.0-dev.32.9, mod API 0.2.37): one skill request for the local player,
// sent through the player's own input exactly as the game's skill screens send it, so the server (hosted or dedicated)
// checks it and pays the Runes as for the player's own click. Native: kiln.client.skill_input in kiln-core
// (native/core/abi/services/kiln_client_skill_input.h); guide: docs/kiln/services/skills.md ("From the local player's
// client"); evidence: docs/re/abilities.md ("The client side of a skill request"). kiln#175.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What one client skill request asks the server for (kiln_client_skill_input.h's <c>KILN_SKILL_INPUT_*</c>
/// ops). Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
public enum ClientSkillAction : uint
{
    /// <summary>Unlock a node: the skill screen's unlock (a skill point; the node must be linked to one the player has).</summary>
    Unlock = 0,

    /// <summary>Unlearn a node: the respec tree's unlearn (the node's Runes).</summary>
    Unlearn = 1,

    /// <summary>Reset the whole tree: the Flame Altar's reskill (Runes for the points spent; free when the world's
    /// free-skills setting is on).</summary>
    ResetAll = 2,
}

/// <summary>Where a client skill request is (<see cref="ClientSkillRequest.State"/>). Since 0.2.0-dev.32.9, mod API
/// 0.2.37.</summary>
/// <remarks>Everything from <see cref="Consumed"/> on is final. Final states never say "unlocked": the server checks points,
/// links and Runes and may refuse; read the tree (<see cref="ClientSkills.Find"/>) to see what it did.</remarks>
public enum ClientSkillRequestState : uint
{
    /// <summary>Not the mod's latest request, or it cannot be read now (the mod unloaded, kiln-core without the service).</summary>
    Unknown = 0,

    /// <summary>Waiting for the input path: the player's own last skill action may not have reached the server yet, or the
    /// game's input is not running (a loading screen, blocked input). <see cref="TimedOut"/> after
    /// <see cref="ClientSkills.RequestQueueMilliseconds"/>.</summary>
    Queued = 1,

    /// <summary>In the local player's input; every input message carries it.</summary>
    Sent = 2,

    /// <summary>On a host: the hosted world's server ran it (it consumed its version): paid and done, or refused.</summary>
    Consumed = 3,

    /// <summary>Reserved for a joined client (the player's skill data the server sends back changed after it was sent). Not
    /// reached today: joined requests are refused before anything is written.</summary>
    Applied = 4,

    /// <summary>Unchanged for ten times <see cref="ClientSkills.RequestHoldMessages"/> observation steps on a host, without
    /// confirmation. Despite its name, delivery and execution are unknown. It does not permit replacing the action with
    /// another request. Read the tree.</summary>
    Delivered = 5,

    /// <summary>The player's own skill action replaced it in the input before it was confirmed (or the player respawned).
    /// It may or may not have run, including on a host if the consumed-version sample was missed. Read the tree.</summary>
    Superseded = 6,

    /// <summary>Still queued after <see cref="ClientSkills.RequestQueueMilliseconds"/>.</summary>
    TimedOut = 7,

    /// <summary>Cancelled while queued (<see cref="ClientSkillRequest.Cancel"/>, or its mod unloaded), its client world
    /// stopped, or the input could not be written.</summary>
    Cancelled = 8,
}

/// <summary>Why a client skill request was refused (<see cref="ClientSkillRequestResult.Refusal"/>). Since 0.2.0-dev.32.9,
/// mod API 0.2.37.</summary>
public enum ClientSkillRefusal : uint
{
    /// <summary>Not refused: the request is queued.</summary>
    None = 0,

    /// <summary>A request (this mod's or another's) is still open: one at a time for the whole client. Ask again when it is
    /// final.</summary>
    Busy = 1,

    /// <summary>No client world is live (the main menu, a loading screen).</summary>
    Stale = 2,

    /// <summary>The calling mod is unloading, or has unloaded: a late call (code of the mod that outlived it, from its own
    /// thread, a timer or an await) asks the server nothing.</summary>
    ModUnloaded = 3,

    /// <summary>kiln.client.skill_input refused it for a reason Kiln.Skills does not check itself;
    /// <see cref="ClientSkillRequestResult.Reason"/> has its answer.</summary>
    Rejected = 4,
}

/// <summary>The answer of <see cref="ClientSkills.Unlock"/>, <see cref="ClientSkills.Unlearn"/> or
/// <see cref="ClientSkills.ResetAll"/>. <see cref="Ok"/> means queued, never "unlocked". Since 0.2.0-dev.32.9, mod API
/// 0.2.37.</summary>
/// <param name="Ok">True when the request was queued.</param>
/// <param name="Reason">Why not; null when queued.</param>
/// <param name="Refusal">Why not, as a value; <see cref="ClientSkillRefusal.None"/> when queued.</param>
/// <param name="Request">The queued request; null when refused.</param>
public sealed record ClientSkillRequestResult(bool Ok, string? Reason, ClientSkillRefusal Refusal, ClientSkillRequest? Request)
    : IKilnResult;

/// <summary>One queued client skill request (<see cref="ClientSkills.Unlock"/>). Any thread; never waits, never throws.
/// Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
[ClientOnly]
public sealed unsafe class ClientSkillRequest
{
    private readonly ulong _owner;

    internal ClientSkillRequest(uint id, ClientSkillAction action, uint node, ulong owner)
    {
        Id = id;
        Action = action;
        Node = node;
        _owner = owner;
    }

    /// <summary>kiln.client.skill_input's id of the request; never 0.</summary>
    public uint Id { get; }

    /// <summary>What it asks for.</summary>
    public ClientSkillAction Action { get; }

    /// <summary>The node (0 for <see cref="ClientSkillAction.ResetAll"/>).</summary>
    public uint Node { get; }

    private ClientSkillInputNative.Status Read()
    {
        var s = new ClientSkillInputNative.Status { Size = (uint)sizeof(ClientSkillInputNative.Status) };
        var t = ClientSkillInputNative.T;
        if (t == null || t->GetStatus(_owner, Id, &s) != ClientSkillInputNative.Ok) s.State = 0;
        return s;
    }

    /// <summary>Where the request is now, read from kiln.client.skill_input. <see cref="ClientSkillRequestState.Unknown"/>
    /// once a newer request of the same mod replaced it, or when it cannot be read.</summary>
    [AnyThread]
    public ClientSkillRequestState State
    {
        get
        {
            var s = Read().State;
            return s <= (uint)ClientSkillRequestState.Cancelled ? (ClientSkillRequestState)s : ClientSkillRequestState.Unknown;
        }
    }

    /// <summary>True once <see cref="State"/> is final (<see cref="ClientSkillRequestState.Consumed"/> or later), or
    /// <see cref="ClientSkillRequestState.Unknown"/>.</summary>
    [AnyThread]
    public bool IsFinal => State is not (ClientSkillRequestState.Queued or ClientSkillRequestState.Sent);

    /// <summary>The input version Kiln wrote (0 before <see cref="ClientSkillRequestState.Sent"/>): what the server compares
    /// with the last one it ran, and what kiln.log's lines name.</summary>
    [AnyThread]
    public uint Version => Read().Version;

    /// <summary>Distinct input observation steps since writing, not a count of delivered network messages.</summary>
    [AnyThread]
    public int Messages => (int)Read().Steps;

    /// <summary>True only when the hosted server confirmed this request's version and its state is
    /// <see cref="ClientSkillRequestState.Consumed"/>. Merely reading a host sample is not confirmation.</summary>
    [AnyThread]
    public bool ConfirmedByHost
    {
        get
        {
            var s = Read();
            return s.State == (uint)ClientSkillRequestState.Consumed && (s.Flags & ClientSkillInputNative.FlagHost) != 0;
        }
    }

    /// <summary>Cancels the request while it is still queued (the mod's latest). A sent request cannot be called back.</summary>
    /// <returns>True when it was queued and is now <see cref="ClientSkillRequestState.Cancelled"/>.</returns>
    [AnyThread]
    public bool Cancel()
    {
        var t = ClientSkillInputNative.T;
        if (t == null) return false;
        uint cancelled = 0;
        return t->CancelFn(_owner, Id, &cancelled) == ClientSkillInputNative.Ok && cancelled != 0;
    }

    /// <summary><c>skill request 4 (Unlock 0xc01ee111)</c>.</summary>
    public override string ToString() => $"skill request {Id} ({Action} 0x{Node:x8})";
}

public static unsafe partial class ClientSkills
{
    /// <summary>The capability row of <see cref="Unlock"/>, <see cref="Unlearn"/> and <see cref="ResetAll"/>: a game client
    /// whose build Kiln proved the game's own skill action path on (sigdb <c>client.skill_input_sites</c>, the input
    /// observation and the build's reflection). Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    public const string RequestCapability = "client.skill_input";

    /// <summary>Base observation grace in steps: a host waits ten times this before a request ends unconfirmed
    /// (<see cref="ClientSkillRequestState.Delivered"/>). This is not an acknowledgement and never permits overwriting an
    /// action. Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    public const int RequestHoldMessages = 60;

    /// <summary>A request still queued after this many milliseconds ends <see cref="ClientSkillRequestState.TimedOut"/>.
    /// Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    public const int RequestQueueMilliseconds = 10000;

    /// <summary>True when <see cref="Unlock"/>, <see cref="Unlearn"/> and <see cref="ResetAll"/> work here: a game client,
    /// <see cref="RequestCapability"/> available. Any thread; never throws. Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    [AnyThread]
    public static bool CanRequest => ClientSkillInputNative.T != null && Capabilities.Is(RequestCapability);

    /// <summary>Asks the server to unlock <paramref name="node"/> for the local player, exactly as the game's skill screen
    /// does: through the player's own input, checked by the server (points, links). Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    /// <param name="node">The node's id (<see cref="ClientSkillNode.Id"/>); not 0.</param>
    /// <returns>Queued, or refused with the reason (<see cref="ClientSkillRefusal.ModUnloaded"/> for a late call, code of a
    /// mod that already unloaded, from its own thread, a timer or an await: it asks nothing). Follow <see cref="ClientSkillRequest.State"/> until it is final, then
    /// read the tree. Joined requests are unavailable: they lack a proven per-action acknowledgement path.
    /// Hosted worlds support chaining with exact consumed-version confirmation.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="node"/> is 0.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="RequestCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(RequestCapability)]
    public static ClientSkillRequestResult Unlock(uint node) => Request(ClientSkillAction.Unlock, node, "ClientSkills.Unlock");

    /// <summary>Asks the server to unlearn <paramref name="node"/> for the local player, as the respec tree does: the server
    /// pays the node's Runes from the player's bag and the base's chests (and Kiln's respec sources), or refuses. Since
    /// 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    /// <param name="node">The node's id; not 0.</param>
    /// <returns>Queued, or refused with the reason (<see cref="ClientSkillRefusal.ModUnloaded"/> for a late call, code of a
    /// mod that already unloaded, from its own thread, a timer or an await: it asks nothing).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="node"/> is 0.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="RequestCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(RequestCapability)]
    public static ClientSkillRequestResult Unlearn(uint node) => Request(ClientSkillAction.Unlearn, node, "ClientSkills.Unlearn");

    /// <summary>Asks the server to reset the local player's whole tree, as the Flame Altar's reskill does: Runes for the
    /// points spent (free when the world's free-skills setting is on), or refused. Since 0.2.0-dev.32.9, mod API 0.2.37.</summary>
    /// <returns>Queued, or refused with the reason (<see cref="ClientSkillRefusal.ModUnloaded"/> for a late call, code of a
    /// mod that already unloaded, from its own thread, a timer or an await: it asks nothing).</returns>
    /// <exception cref="KilnUnavailableException"><see cref="RequestCapability"/> is off here.</exception>
    /// <exception cref="InvalidOperationException">Called outside mod code.</exception>
    [AnyThread, ClientOnly, RequiresCapability(RequestCapability)]
    public static ClientSkillRequestResult ResetAll() => Request(ClientSkillAction.ResetAll, 0, "ClientSkills.ResetAll");

    private static ClientSkillRequestResult Request(ClientSkillAction action, uint node, string api)
    {
        if (action != ClientSkillAction.ResetAll && node == 0)
            throw new ArgumentOutOfRangeException(nameof(node), node, "a skill node id is never 0");
        // A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) asks
        // nothing of the server and answers ModUnloaded, before the capability checks, so it never throws from there.
        if (!SkillsInternals.TryCaller(api, out var caller))
            return Refused(ClientSkillRefusal.ModUnloaded, caller is null ? "the mod has unloaded" : $"mod '{caller.Info.Id}' has unloaded");
        var t = ClientSkillInputNative.T;
        if (t == null) throw ServiceCaps.Unavailable(RequestCapability, $"{api}: kiln.client.skill_input is not here (a Kiln before 0.2.0-dev.32.9, or a dedicated server)");
        if (!Capabilities.Is(RequestCapability)) throw ServiceCaps.Unavailable(RequestCapability, api);
        var mod = caller
            ?? throw new InvalidOperationException($"{api} must be called from mod code (OnLoad, a tick, a client tick, Client.Post work, an event handler or a Kiln task)");
        var owner = SkillsInternals.OwnerOf(mod);
        var q = new ClientSkillInputNative.Request { Size = (uint)sizeof(ClientSkillInputNative.Request), Op = (uint)action, Node = node };
        uint id = 0;
        var rc = t->Submit(owner, 0, &q, &id);
        return rc switch
        {
            ClientSkillInputNative.Ok when id != 0 => new ClientSkillRequestResult(true, null, ClientSkillRefusal.None,
                new ClientSkillRequest(id, action, node, owner)),
            ClientSkillInputNative.ErrBusy => Refused(ClientSkillRefusal.Busy,
                "another skill request (this mod's or another's) is still open; ask again when it is final"),
            ClientSkillInputNative.ErrStale => Refused(ClientSkillRefusal.Stale, "no client world is live (the main menu or a loading screen)"),
            ClientSkillInputNative.Revoked => Refused(ClientSkillRefusal.ModUnloaded, $"mod '{mod.Info.Id}' is unloading"),
            ClientSkillInputNative.Unavailable => throw ServiceCaps.Unavailable(RequestCapability, $"{api}: kiln.client.skill_input answered unavailable"),
            ClientSkillInputNative.InvalidArgument when owner == 0 =>
                throw new InvalidOperationException($"{api}: mod '{mod.Info.Id}' has no native owner (it was not loaded by Kiln's host)"),
            _ => Refused(ClientSkillRefusal.Rejected, $"kiln.client.skill_input refused the request ({rc})"),
        };
    }

    private static ClientSkillRequestResult Refused(ClientSkillRefusal refusal, string reason) => new(false, reason, refusal, null);
}

/// <summary>The blittable mirror of kiln.client.skill_input v1 (kiln_client_skill_input.h): the request 16 bytes, the
/// status 40, the table 32 (x64). Kiln.Players.Tests' ClientSkillRequestTests check every size and offset.</summary>
internal static unsafe class ClientSkillInputNative
{
    public const string Service = "kiln.client.skill_input";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, Unavailable = 3, Revoked = 6;
    public const int ErrBusy = 200, ErrStale = 201;  // KILN_SKILL_INPUT_ERR_BUSY, _STALE
    public const uint FlagHost = 1, FlagUnconfirmed = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Request
    {
        public uint Size, Op, Node, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size, State, Op, Node, Player, Version, Flags, Steps;
        public ulong AgeMs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Request*, uint*, int> Submit;
        public delegate* unmanaged[Cdecl]<ulong, uint, Status*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint*, int> CancelFn;
    }

    internal static bool LayoutOk => sizeof(Request) == 16 && sizeof(Status) == 40 && sizeof(Table) == 32;

    // The table found under a backend (a test swaps backends; a game has one).
    private sealed record Found(IKilnBackend Backend, nint Table);
    private static volatile Found? _found;

    /// <summary>The table, or null when this Kiln has no kiln.client.skill_input (or a short one).</summary>
    public static Table* T
    {
        get
        {
            if (!LayoutOk) return null;
            var backend = Backend.Current;
            if (_found is { } found && ReferenceEquals(found.Backend, backend)) return (Table*)found.Table;
            var t = (Table*)SkillsInternals.Service(Service, Version);
            if (t == null || t->Header.Size < (uint)sizeof(Table) || t->Submit == null || t->GetStatus == null || t->CancelFn == null)
                return null;
            _found = new Found(backend, (nint)t);
            return t;
        }
    }
}
