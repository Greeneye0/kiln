// SPDX-License-Identifier: MIT
// Base members (since 0.2.0-dev.32.16, Kiln Shaper K12): who belongs to a base, kept by Kiln for every mod, and whether a player
// may build in a base. The game keeps no owner of a base (docs/re/admin-protect.md 4): what a player may do in any base is
// their user group's rights, the same for every base. So a base's owner and members are a mod's record; Kiln keeps one per
// Flame Altar (the altar's own id, which the game saves with it and which never changes), any mod reads and writes it, and
// Bases.MayBuild combines it with the user group's EditBase right. Kiln decides nothing else: who may change a base's members
// (an admin page, the owner's command) and what a mod lets a player do with the answer are the mods'. Kept records are in
// kiln/data/kiln-bases/members.json (for every world the server runs: altar ids are GUIDs); a record its writer keeps itself
// (Kiln.Admin's owners, from its own bases.json) is held for the session only. Rows bases.members and bases.may_build.
// docs/kiln/services/stations.md "Base members and who may build".
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Who belongs to a base: its owner and its members, as a mod wrote them (<see cref="BaseMembers.Set"/>), kept by one
/// of the base's Flame Altars. Since 0.2.0-dev.32.16.</summary>
/// <remarks>A base's id changes when an overlapping altar comes or goes (<see cref="BaseId"/>); the altar's own id
/// (<see cref="BaseAltar.Id"/>) never does, so a membership is kept by that, and a base's membership is that of the first of
/// its altars that has one (<see cref="BaseMembers.Of"/>). Any thread.</remarks>
[ServerOnly]
public sealed record BaseMembership
{
    internal BaseMembership(BaseId altar, ulong owner, IReadOnlyList<ulong> members, string by, DateTimeOffset changed, bool kept)
    {
        Altar = altar;
        Owner = owner;
        Members = members;
        By = by;
        Changed = changed;
        Kept = kept;
    }

    /// <summary>The Flame Altar it is kept by: the altar's own id (<see cref="BaseAltar.Id"/>).</summary>
    public BaseId Altar { get; }

    /// <summary>The owner's SteamID64; 0 when the writer names no owner (Kiln.Admin, for one, lists a base's team or players
    /// as <see cref="Members"/>).</summary>
    public ulong Owner { get; }

    /// <summary>The other players who belong to the base, by SteamID64, each once, in the order the writer gave them. Never
    /// holds <see cref="Owner"/> or 0.</summary>
    public IReadOnlyList<ulong> Members { get; }

    /// <summary>The mod that wrote it last (its id; <c>kiln</c> when no mod's code did).</summary>
    public string By { get; }

    /// <summary>When it was written (UTC).</summary>
    public DateTimeOffset Changed { get; }

    /// <summary>True when Kiln keeps it in <c>kiln/data/kiln-bases/members.json</c>; false when its writer keeps it itself and
    /// writes it again after each start (<see cref="BaseMembers.Set"/>'s <c>keep</c>).</summary>
    public bool Kept { get; }

    /// <summary>Whether the player with this SteamID64 is the owner or a member (0: never).</summary>
    public bool Has(ulong steamId) => steamId != 0 && (steamId == Owner || Members.Contains(steamId));

    /// <summary>What players call the base it is kept by, never null or empty: a name made from the altar's id (a membership
    /// is read without the world; <see cref="BaseBuildCheck.DisplayName"/> has the name a player gave the base).</summary>
    public string DisplayName => BaseMembersCore.DerivedName(Altar);

    /// <summary>The membership in one line, for a log.</summary>
    public override string ToString() =>
        $"base of altar {Altar}: owner {(Owner == 0 ? "none" : Owner.ToString(System.Globalization.CultureInfo.InvariantCulture))}, " +
        $"{Members.Count} member(s), by {By}{(Kept ? "" : " (not kept by Kiln)")}";
}

/// <summary>Why <see cref="BaseMembers.Set"/> or <see cref="BaseMembers.Remove"/> did nothing. Since 0.2.0-dev.32.16.</summary>
public enum BaseMembershipRefusal
{
    /// <summary>Not refused.</summary>
    None = 0,
    /// <summary><see cref="BaseMembers.Remove"/>: no membership is kept by this altar.</summary>
    NotFound = 1,
    /// <summary>Kiln already holds <see cref="BaseMembers.MaxRecords"/> memberships; a new altar is refused (one it holds can
    /// still change).</summary>
    Full = 2,
    /// <summary>Kiln's file could not be written (a full disk, a folder that cannot be written): nothing changed, in memory or
    /// on disk.</summary>
    NotSaved = 3,
}

/// <summary>The answer of <see cref="BaseMembers.Set"/> and <see cref="BaseMembers.Remove"/>. Since 0.2.0-dev.32.16.</summary>
[ServerOnly]
public sealed record BaseMembershipResult : IKilnResult
{
    internal BaseMembershipResult(BaseMembershipRefusal refusal, BaseMembership? membership, string? reason)
    {
        Refusal = refusal;
        Membership = membership;
        Reason = refusal == BaseMembershipRefusal.None ? null : reason ?? refusal.ToString();
    }

    /// <summary>True when it happened.</summary>
    public bool Ok => Refusal == BaseMembershipRefusal.None;

    /// <summary>Why not; <see cref="BaseMembershipRefusal.None"/> when <see cref="Ok"/>.</summary>
    public BaseMembershipRefusal Refusal { get; }

    /// <summary>Set: the membership kept now. Remove: the one taken away. Null when refused.</summary>
    public BaseMembership? Membership { get; }

    /// <summary>Why it did not happen, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>The answer in one line.</summary>
    public override string ToString() => Ok ? $"ok: {Membership}" : $"refused ({Refusal}): {Reason}";
}

/// <summary>
/// Who belongs to a base, kept by Kiln for every mod (since 0.2.0-dev.32.16): an owner and members per base, by SteamID64,
/// kept by one of the base's Flame Altars (its own id, <see cref="BaseAltar.Id"/>). The game keeps no owner of a base: a mod
/// writes them (an admin page, an owner's command, the player who placed the altar: the mod's choice) and any mod reads them;
/// <see cref="Bases.MayBuild(Player, WorldPosition)"/> combines them with the user group's base right. Reads on any thread,
/// writes on the tick thread of the server world. Capability <c>bases.members</c>.
/// </summary>
/// <remarks>
/// <para>Kiln keeps a written membership in <c>kiln/data/kiln-bases/members.json</c> (for every world the server runs: altar
/// ids are GUIDs), unless its writer keeps it itself (<c>keep: false</c>): Kiln.Admin gives each base's owners from its own
/// <c>bases.json</c> that way, again after each start. One membership per altar: the last write wins, whichever mod made it
/// (<see cref="BaseMembership.By"/> says which).</para>
/// <para>A file that cannot be read is left as it is for the operator, and the row is off (<c>faulted</c>) until it is fixed
/// or removed: Kiln never answers "no members" for records it could not read.</para>
/// </remarks>
/// <example><code>
/// if (BaseMembers.Available &amp;&amp; Bases.At(at) is { } b &amp;&amp; BaseMembers.Of(b) is null)
/// {
///     var r = BaseMembers.Set(b.Altars[0].Id, player.SteamId, []);   // this mod's rule: the first to build here owns the base
///     if (!r.Ok) Log.Warn($"the base's owner was not kept: {r.Reason}");
/// }
/// </code></example>
[ServerOnly]
public static class BaseMembers
{
    /// <summary>The capability row of the store (<c>bases.members</c>).</summary>
    public const string Capability = BaseMembersCore.Capability;

    /// <summary>The most memberships Kiln holds (<see cref="BaseMembershipRefusal.Full"/> past it).</summary>
    public const int MaxRecords = BaseMembersCore.DefaultMaxRecords;

    /// <summary>The most members one base has, beside its owner.</summary>
    public const int MaxMembers = 64;

    /// <summary>True when the store works here now: the bases are read in this process (<c>stations.read</c>), Kiln's file was
    /// read (or there is none yet), and a server world's bases are here (<see cref="Bases.Available"/>: a dedicated server or
    /// a hosting client; a joined client has none, its server keeps them). Any thread.</summary>
    [AnyThread]
    public static bool Available => BaseMembersCore.Started() && Capabilities.Is(Capability) && Bases.Available;

    /// <summary>Every membership Kiln holds now, by altar id. Any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>bases.members</c> is off.</exception>
    [AnyThread, RequiresCapability("bases.members")]
    public static IReadOnlyList<BaseMembership> All
    {
        get
        {
            BaseMembersCore.CheckRead("BaseMembers.All");
            return BaseMembersCore.Store.All();
        }
    }

    /// <summary>The membership kept by this Flame Altar (its own id, <see cref="BaseAltar.Id"/>); null when none. Any thread.</summary>
    /// <exception cref="KilnUnavailableException"><c>bases.members</c> is off.</exception>
    [AnyThread, RequiresCapability("bases.members")]
    public static BaseMembership? Get(BaseId altar)
    {
        BaseMembersCore.CheckRead("BaseMembers.Get");
        return BaseMembersCore.Store.Get(altar);
    }

    /// <summary>A base's membership: that of the first of its altars (in <see cref="BaseInfo.Altars"/>' order) that has one;
    /// null when none has. Any thread.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="base"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>bases.members</c> is off.</exception>
    [AnyThread, RequiresCapability("bases.members")]
    public static BaseMembership? Of(BaseInfo @base)
    {
        ArgumentNullException.ThrowIfNull(@base);
        BaseMembersCore.CheckRead("BaseMembers.Of");
        return BaseMembersCore.Store.Of(@base);
    }

    /// <summary>Writes the membership kept by a Flame Altar, in place of the one it had (whoever wrote that).</summary>
    /// <param name="altar">The altar's own id (<see cref="BaseAltar.Id"/>, from <see cref="Bases.All"/> or <see cref="Bases.At"/>).
    /// Kiln does not check that a base has it now: a mod may keep members for a base whose world is not loaded.</param>
    /// <param name="owner">The owner's SteamID64; 0 for none.</param>
    /// <param name="members">The other players, by SteamID64 (the owner and repeats are dropped); at most
    /// <see cref="MaxMembers"/>.</param>
    /// <param name="keep">True (the default): Kiln keeps it in its file. False: only for this session; the writer keeps it
    /// itself and writes it again after each start (a kept one it replaces leaves the file).</param>
    /// <returns>Ok with the membership; refused (<see cref="BaseMembershipRefusal.Full"/>,
    /// <see cref="BaseMembershipRefusal.NotSaved"/>) with nothing changed.</returns>
    /// <exception cref="ArgumentException">No altar, a member 0, more than <see cref="MaxMembers"/> members, or neither an owner nor a
    /// member (<see cref="Remove"/> takes a membership away).</exception>
    /// <exception cref="ArgumentNullException"><paramref name="members"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>bases.members</c> is off.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("bases.members")]
    public static BaseMembershipResult Set(BaseId altar, ulong owner, IReadOnlyCollection<ulong> members, bool keep = true)
    {
        BaseMembersCore.CheckWrite("BaseMembers.Set");
        ArgumentNullException.ThrowIfNull(members);
        if (altar.IsNone) throw new ArgumentException("no altar: a Flame Altar's own id (BaseAltar.Id)", nameof(altar));
        if (members.Contains(0UL)) throw new ArgumentException("Steam id 0 names nobody", nameof(members));
        var list = members.Where(m => m != owner).Distinct().ToArray();
        if (list.Length > MaxMembers) throw new ArgumentException($"at most {MaxMembers} members beside the owner", nameof(members));
        if (owner == 0 && list.Length == 0)
            throw new ArgumentException("a membership names an owner or a member (BaseMembers.Remove takes one away)", nameof(members));
        var m = new BaseMembership(altar, owner, list, BaseMembersCore.Who(), BaseMembersCore.Clock(), keep);
        return BaseMembersCore.Store.Put(m);
    }

    /// <summary>Takes away the membership kept by a Flame Altar (whoever wrote it).</summary>
    /// <returns>Ok with the membership that was there; refused with <see cref="BaseMembershipRefusal.NotFound"/> (none was) or
    /// <see cref="BaseMembershipRefusal.NotSaved"/> (Kiln's file could not be written: it stays).</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>bases.members</c> is off.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("bases.members")]
    public static BaseMembershipResult Remove(BaseId altar)
    {
        BaseMembersCore.CheckWrite("BaseMembers.Remove");
        return BaseMembersCore.Store.Remove(altar);
    }
}

/// <summary>What <see cref="Bases.MayBuild(Player, WorldPosition)"/> answers. Since 0.2.0-dev.32.16.</summary>
public enum BaseBuildAnswer
{
    /// <summary>No base there: the base right does not apply (allowed). What may be built outside bases is not asked.</summary>
    NotInBase = 0,
    /// <summary>The player owns the base (allowed).</summary>
    Owner = 1,
    /// <summary>The player is a member of the base (allowed).</summary>
    Member = 2,
    /// <summary>No mod keeps members for the base: the game's own rule, the user group's base right, decides (allowed). A mod
    /// that lets players build only in their own bases refuses this one.</summary>
    Unowned = 3,
    /// <summary>The base has an owner or members, and the player is none of them (refused). Also a player whose Steam id is not
    /// known.</summary>
    NotMember = 4,
    /// <summary>The player's user group may not edit bases (its base right, the game's CanEditBase; refused, whatever the
    /// members).</summary>
    NoGroupRight = 5,
    /// <summary>The player's user group rights cannot be read on this server (the player's rights are not known): refused,
    /// never guessed.</summary>
    GroupRightUnknown = 6,
}

/// <summary>Whether a player may build in a base: the base's members (<see cref="BaseMembers"/>) and the player's user group's
/// base right, with the facts behind the answer. Since 0.2.0-dev.32.16.</summary>
[ServerOnly]
public sealed record BaseBuildCheck
{
    internal BaseBuildCheck(BaseBuildAnswer answer, BaseInfo? @base, BaseMembership? membership, string reason, string displayName)
    {
        Answer = answer;
        Base = @base;
        Membership = membership;
        Reason = reason;
        DisplayName = displayName;
    }

    /// <summary>True when the player may build there: <see cref="BaseBuildAnswer.NotInBase"/>, <see cref="BaseBuildAnswer.Owner"/>,
    /// <see cref="BaseBuildAnswer.Member"/> or <see cref="BaseBuildAnswer.Unowned"/>. A mod with a stricter rule reads
    /// <see cref="Answer"/> ("own bases only": Owner or Member).</summary>
    public bool Allowed => Answer is BaseBuildAnswer.NotInBase or BaseBuildAnswer.Owner or BaseBuildAnswer.Member or BaseBuildAnswer.Unowned;

    /// <summary>Why, as a kind.</summary>
    public BaseBuildAnswer Answer { get; }

    /// <summary>The base asked about; null for <see cref="BaseBuildAnswer.NotInBase"/>.</summary>
    public BaseInfo? Base { get; }

    /// <summary>The base's membership; null when none is kept (or no base).</summary>
    public BaseMembership? Membership { get; }

    /// <summary>Why, in words (never null or empty).</summary>
    public string Reason { get; }

    /// <summary>What players call the base, never null or empty: the name a player gave its first Flame Altar, else a name made
    /// from the altar's id; "no base" for <see cref="BaseBuildAnswer.NotInBase"/>.</summary>
    public string DisplayName { get; }

    /// <summary>The answer in one line.</summary>
    public override string ToString() => $"{(Allowed ? "allowed" : "refused")} ({Answer}) in {DisplayName}: {Reason}";
}

public static partial class Bases
{
    /// <summary>The capability row of <see cref="MayBuild(Player, WorldPosition)"/> (<c>bases.may_build</c>): the bases are
    /// read here (<c>stations.read</c>), the members are (<c>bases.members</c>), and so are the players' user group rights
    /// (<c>players.records</c>). Since 0.2.0-dev.32.16.</summary>
    public const string MayBuildCapability = BaseMembersCore.MayBuildCapability;

    /// <summary>True when <see cref="MayBuild(Player, WorldPosition)"/> answers now: its row is on and a server world's bases
    /// are read here (<see cref="Available"/>). Any thread. Since 0.2.0-dev.32.16.</summary>
    [AnyThread]
    public static bool MayBuildAvailable => BaseMembersCore.Started() && Capabilities.Is(MayBuildCapability) && Available;

    /// <summary>Whether <paramref name="player"/> may build at <paramref name="position"/> as far as bases go: in the base the
    /// game's own lookup puts there (<see cref="At"/>), the player's user group must have the base right
    /// (<see cref="PlayerPermissions.EditBase"/>, the game's own rule for every base), and when a mod keeps members for that
    /// base (<see cref="BaseMembers.Of"/>), the player must be its owner or a member. Outside bases: allowed
    /// (<see cref="BaseBuildAnswer.NotInBase"/>). Kiln decides nothing more: an admin's bypass, "own bases only" (an
    /// <see cref="BaseBuildAnswer.Unowned"/> base refused) or what is built are the calling mod's. Since 0.2.0-dev.32.16.</summary>
    /// <param name="player">The player (<see cref="Players.Find(EntityId)"/>): its Steam id and user group rights are read.</param>
    /// <param name="position">Where, in world metres.</param>
    /// <exception cref="ArgumentNullException"><paramref name="player"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>bases.may_build</c> is off (also while the members file cannot be read:
    /// never answered as unowned), or no server world's bases are read here.</exception>
    /// <example><code>
    /// var check = Bases.MayBuild(player, target);
    /// if (!check.Allowed) { Notices.Show(player.Entity, $"Not in {check.DisplayName}: {check.Reason}"); return; }
    /// </code></example>
    [ServerOnly, TickThreadOnly, RequiresCapability("bases.may_build")]
    public static BaseBuildCheck MayBuild(Player player, WorldPosition position)
    {
        ArgumentNullException.ThrowIfNull(player);
        BaseMembersCore.CheckMayBuild("Bases.MayBuild");
        return At(position) is { } b ? BaseMembersCore.Check(player, b) : BaseMembersCore.NoBase;
    }

    /// <summary>As <see cref="MayBuild(Player, WorldPosition)"/>, for a base already found (<see cref="All"/>, <see cref="At"/>):
    /// for an edit that covers more than one point, ask once per base it touches. Since 0.2.0-dev.32.16.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="player"/> or <paramref name="base"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>bases.may_build</c> is off, or no server world's bases are read here (a
    /// joined client, also for a base found before).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("bases.may_build")]
    public static BaseBuildCheck MayBuild(Player player, BaseInfo @base)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(@base);
        BaseMembersCore.CheckMayBuild("Bases.MayBuild");
        return BaseMembersCore.Check(player, @base);
    }
}

/// <summary>Starts the base members' rows at the first service tick (ServiceTick.AutoStart), so <c>bases.members</c> and
/// <c>bases.may_build</c> are there before any mod asks.</summary>
internal static class BaseMembersStartup
{
    static BaseMembersStartup() => BaseMembersCore.Started();
}

/// <summary>Kiln.Host starts this before the mods load (ServiceTick.EarlyStart): the members file is read on the pool while
/// Kiln and the world load, so the rows' first report at the first service tick and a mod's first check find it read
/// (0.2.0-dev.32.37, HTR: the first read came on the tick and waited for a slow disk). It is never answered from
/// before it is read: a check that comes first waits for that read (the store's lock), as it read the file itself before.</summary>
internal static class BaseMembersWarm
{
    static BaseMembersWarm()
    {
        if (OffTickPoller.InlineForTests) return;  // test kits read it in their steps
        ThreadPool.UnsafeQueueUserWorkItem(static _ =>
        {
            try
            {
                _ = BaseMembersCore.Store.Broken;  // reads the file (under the store's lock), once
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // the first check reads it then
            }
        }, null);
    }
}

/// <summary>The store, the rows and the checks behind <see cref="BaseMembers"/> and <see cref="Bases.MayBuild(Player, WorldPosition)"/>.</summary>
internal static class BaseMembersCore
{
    internal const string Capability = "bases.members";
    internal const string MayBuildCapability = "bases.may_build";
    internal const string PlayersRecords = "players.records";
    internal const int DefaultMaxRecords = 4096;

    /// <summary>Tests: a lower cap.</summary>
    internal static int MaxRecords = DefaultMaxRecords;
    /// <summary>Where kept memberships are; tests name another place (the test kit's kiln folder is the default's root).</summary>
    internal static Func<string> StorePath = DefaultPath;
    internal static Func<DateTimeOffset> Clock = static () => DateTimeOffset.UtcNow;

    private static string DefaultPath() => Path.Combine(KilnPaths.Root, "data", "kiln-bases", "members.json");

    private static readonly object Gate = new();
    private static MemberStore? _store;

    /// <summary>The store of the file at <see cref="StorePath"/> (a new one when the path changed: a test kit's new harness).</summary>
    internal static MemberStore Store
    {
        get
        {
            var path = StorePath();
            lock (Gate)
            {
                if (_store is null || !string.Equals(_store.Path, path, StringComparison.Ordinal)) _store = new MemberStore(path);
                return _store;
            }
        }
    }

    /// <summary>Tests: the rows' refresh now (as the service tick does every 25 steps).</summary>
    internal static void RefreshRows() => Rows.Refresh();

    internal static void ResetForTests()
    {
        lock (Gate) _store = null;
        MaxRecords = DefaultMaxRecords;
        StorePath = DefaultPath;
        Clock = static () => DateTimeOffset.UtcNow;
        Rows.Refresh();
    }

    // ---- rows ----
    // Static rows that follow their inputs (stations.read, players.records): reported at the first service tick
    // (BaseMembersStartup), at the first use and every 25 steps.
    internal static readonly ServiceCapRows Rows = new("kiln.bases members", Report, everySteps: 25);

    /// <summary>The rows are reported (any thread). True, so a guard can ask it first.</summary>
    internal static bool Started()
    {
        Rows.Ensure();
        return true;
    }

    private static void Report()
    {
        StationsCore.Rows.Ensure();  // stations.read lowered first where kiln.stations' table is missing
        var stations = Capabilities.Is(Stations.ReadCapability);
        var broken = stations ? Store.LookAgain() : null;  // reads the file the first time, and again once a broken one changed
        if (!stations)
        {
            var (r, t) = ServiceCaps.Cause(CapabilityReason.ServiceMissing,
                $"needs {Stations.ReadCapability}: the bases are not read in this process", Stations.ReadCapability);
            ServiceCaps.Report(Capability, CapabilityState.Unavailable, r, t);
            ServiceCaps.Report(MayBuildCapability, CapabilityState.Unavailable, r, t);
            return;
        }
        if (broken is not null)
        {
            ServiceCaps.Report(Capability, CapabilityState.Unavailable, CapabilityReason.Faulted, broken);
            ServiceCaps.Report(MayBuildCapability, CapabilityState.Unavailable, CapabilityReason.Faulted, $"needs {Capability}: {broken}");
            return;
        }
        ServiceCaps.Report(Capability, CapabilityState.Available);
        ServiceCaps.Static(MayBuildCapability, Capabilities.Is(PlayersRecords), CapabilityReason.ServiceMissing,
            $"needs {PlayersRecords}: the players' user group rights are not read here", PlayersRecords);
    }

    internal static void CheckRead(string api)
    {
        Started();
        if (!Capabilities.Is(Capability)) throw ServiceCaps.Unavailable(Capability, $"{api} cannot read");
        ServerWorld(api, Capability);
    }

    internal static void CheckWrite(string api)
    {
        Started();
        Services.RequireTickThread(api);
        if (!Capabilities.Is(Capability)) throw ServiceCaps.Unavailable(Capability, $"{api} cannot run");
        ServerWorld(api, Capability);
    }

    // a joined client reads no server world's bases (Bases.All refuses there too): its server keeps the members, so "none"
    // here would be a wrong answer
    private static void ServerWorld(string api, string capability)
    {
        if (!Bases.Available)
            throw new KilnUnavailableException(capability, $"{api}: no server world's bases are read here (a joined client: the server keeps the members)");
    }

    internal static void CheckMayBuild(string api)
    {
        Started();
        Services.RequireTickThread(api);
        if (!Capabilities.Is(MayBuildCapability)) throw ServiceCaps.Unavailable(MayBuildCapability, $"{api} cannot answer");
        // a base found before (MayBuild(player, BaseInfo)) on a joined client: no members here, never "unowned, allowed"
        ServerWorld(api, MayBuildCapability);
        // the store's own state, not only the row's: a file found broken since the last report fails closed at once
        if (Store.Broken is { } broken) throw new KilnUnavailableException(MayBuildCapability, $"{api}: {broken}");
    }

    internal static string Who() => ModContext.CurrentMod?.Info.Id ?? "kiln";

    internal static string DerivedName(BaseId altar) => $"Flame Altar base {altar.Value.ToString("N")[..8]}";

    internal static readonly BaseBuildCheck NoBase = new(BaseBuildAnswer.NotInBase, null, null, "no base there: the base right does not apply", "no base");

    /// <summary>The answer for a base (tick thread: the base's name is read from its altar).</summary>
    internal static BaseBuildCheck Check(Player player, BaseInfo b)
    {
        var membership = Store.Of(b);
        var name = b.DisplayName;
        BaseBuildCheck Answer(BaseBuildAnswer a, string why) => new(a, b, membership, why, name);
        if (!player.PermissionsKnown)
            return Answer(BaseBuildAnswer.GroupRightUnknown, "the player's user group rights cannot be read on this server: refused, not guessed");
        if (!player.Can(PlayerPermissions.EditBase))
            return Answer(BaseBuildAnswer.NoGroupRight, "the player's user group may not edit bases (CanEditBase)");
        if (membership is null)
            return Answer(BaseBuildAnswer.Unowned, "no mod keeps members for this base: the user group's base right decides");
        if (player.SteamId != 0 && player.SteamId == membership.Owner) return Answer(BaseBuildAnswer.Owner, "the player owns the base");
        if (membership.Has(player.SteamId)) return Answer(BaseBuildAnswer.Member, "the player is a member of the base");
        return Answer(BaseBuildAnswer.NotMember, player.SteamId == 0
            ? "the base has members and the player's Steam id is not known"
            : "the base has members and the player is not one of them");
    }
}

/// <summary>The memberships: in memory for the process, the kept ones in one JSON file, written whole (a temporary file, then a
/// move) at each change of a kept one and read once. Every member locks.</summary>
internal sealed class MemberStore(string path)
{
    private readonly object _lock = new();
    private Dictionary<BaseId, BaseMembership>? _records;
    private string? _broken;
    // the broken file as it was when it failed (exists, length, last write): read again only once it changed
    private (bool, long, DateTime) _brokenStamp;
    private bool _brokenByAccess;  // the file could not be opened (not its content): tried again at each refresh
    private string? _logged;       // the last failure said in the log (a refresh that fails the same way says nothing)

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Path { get; } = path;

    // the file: SteamID64s as strings (JSON readers that keep numbers as doubles lose their last digits)
    private sealed record FileRow(string Altar, string? Owner, string[]? Members, string? By, DateTimeOffset Changed);
    private sealed record FileShape(int Format, List<FileRow>? Bases);

    /// <summary>Why the file could not be read; null when it was (or there is none).</summary>
    public string? Broken
    {
        get
        {
            lock (_lock)
            {
                Load();
                return _broken;
            }
        }
    }

    /// <summary>The rows' refresh: <see cref="Broken"/>, after reading a broken file again once the operator fixed or removed it
    /// (it changed since it failed). Nothing was answered or written from it meanwhile, so nothing is lost.</summary>
    public string? LookAgain()
    {
        lock (_lock)
        {
            // the file as the off-tick look found it (WatchedFiles: no stat on the server tick every 25 steps while it is broken;
            // HTR, 2026-12-10, a stat on the tick held the hosted world on a slow disk): read again once the look could read
            // it (broken by access) or it changed (broken content)
            // (a look not done yet, Pending, is no news: the file stays broken until the look has seen it)
            if (_broken is not null && WatchedFiles.Get(Path) is { Pending: false } seen &&
                (_brokenByAccess ? seen.Content is not null || !seen.Exists : StampOf(seen) != _brokenStamp))
            {
                _records = null;
                _broken = null;
            }
            Load();
            return _broken;
        }
    }

    private static (bool, long, DateTime) StampOf(WatchedFiles.Text seen) =>
        seen.Exists ? (true, seen.Stamp.Length, new DateTime(seen.Stamp.Ticks, DateTimeKind.Utc)) : default;

    private (bool, long, DateTime) Stamp()
    {
        try
        {
            var f = new FileInfo(Path);
            return f.Exists ? (true, f.Length, f.LastWriteTimeUtc) : default;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    private Dictionary<BaseId, BaseMembership> Load()
    {
        if (_records is not null) return _records;
        var records = new Dictionary<BaseId, BaseMembership>();
        try
        {
            if (!File.Exists(Path))
            {
                _logged = null;
                return _records = records;
            }
            var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(Path), Json) ?? throw new JsonException("the file is empty");
            if (f.Format != 1) throw new JsonException($"format {f.Format} is not one this Kiln reads");
            foreach (var row in f.Bases ?? [])
            {
                if (row is null || !Guid.TryParse(row.Altar, out var g) || g == Guid.Empty) throw new JsonException("a row names no altar");
                var owner = row.Owner is null ? 0 : ulong.Parse(row.Owner, System.Globalization.CultureInfo.InvariantCulture);
                var members = (row.Members ?? []).Select(m => ulong.Parse(m, System.Globalization.CultureInfo.InvariantCulture))
                    .Where(m => m != 0 && m != owner).Distinct().ToArray();
                // the caps of Set hold on read too: a file over them is broken (hand-edited, or from another Kiln), not cut
                if (members.Length > BaseMembers.MaxMembers)
                    throw new JsonException($"the base of altar {g} has {members.Length} members, over the cap of {BaseMembers.MaxMembers} members");
                if (owner == 0 && members.Length == 0) continue;
                var id = new BaseId(g);
                records[id] = new BaseMembership(id, owner, members, row.By ?? "kiln", row.Changed, kept: true);
                if (records.Count > BaseMembersCore.MaxRecords)
                    throw new JsonException($"it keeps the members of more than {BaseMembersCore.MaxRecords} bases, over the cap");
            }
            _records = records;
            _logged = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or OverflowException or
                                      ArgumentException)  // ArgumentNullException: a member written as null
        {
            // left as it is for the operator; nothing is answered from it, not even the rows read before (the rows are off) until
            // it is fixed or removed
            _records = [];
            _brokenStamp = Stamp();
            _brokenByAccess = e is IOException or UnauthorizedAccessException;
            _broken = $"Kiln's base members file {Path} cannot be read ({e.Message}): it is left as it is; fix or remove it";
            if (_broken != _logged) Backend.Current.Log(0, LogLevel.Error, "kiln.bases: " + _broken);
            _logged = _broken;
        }
        return _records;
    }

    public IReadOnlyList<BaseMembership> All()
    {
        lock (_lock) return Load().Values.OrderBy(m => m.Altar.Value).ToArray();
    }

    public BaseMembership? Get(BaseId altar)
    {
        lock (_lock) return Load().GetValueOrDefault(altar);
    }

    public BaseMembership? Of(BaseInfo b)
    {
        lock (_lock)
        {
            var records = Load();
            foreach (var a in b.Altars)
                if (records.TryGetValue(a.Id, out var m)) return m;
            return null;
        }
    }

    public BaseMembershipResult Put(BaseMembership m)
    {
        lock (_lock)
        {
            var records = Load();
            if (_broken is not null) return new(BaseMembershipRefusal.NotSaved, null, _broken);
            var old = records.GetValueOrDefault(m.Altar);
            if (old is null && records.Count >= BaseMembersCore.MaxRecords)
                return new(BaseMembershipRefusal.Full, null, $"Kiln already keeps the members of {BaseMembersCore.MaxRecords} bases");
            var next = new Dictionary<BaseId, BaseMembership>(records) { [m.Altar] = m };
            // the file changes when a kept membership comes, changes or goes
            if ((m.Kept || old is { Kept: true }) && Save(next) is { } why) return new(BaseMembershipRefusal.NotSaved, null, why);
            _records = next;
            return new(BaseMembershipRefusal.None, m, null);
        }
    }

    public BaseMembershipResult Remove(BaseId altar)
    {
        lock (_lock)
        {
            var records = Load();
            if (!records.TryGetValue(altar, out var old))
                return new(BaseMembershipRefusal.NotFound, null, $"no base members are kept by the altar {altar}");
            var next = new Dictionary<BaseId, BaseMembership>(records);
            next.Remove(altar);
            if (old.Kept && Save(next) is { } why) return new(BaseMembershipRefusal.NotSaved, null, why);
            _records = next;
            return new(BaseMembershipRefusal.None, old, null);
        }
    }

    // Writes the kept ones of `records`; the caller makes them the records only when this returned null (a write that fails
    // leaves the memberships as they were, in memory and on disk). -> why it failed, or null.
    private string? Save(Dictionary<BaseId, BaseMembership> records)
    {
        if (_broken is not null) return _broken;
        var rows = records.Values.Where(m => m.Kept).OrderBy(m => m.Altar.Value).Select(m => new FileRow(m.Altar.Value.ToString(),
            m.Owner == 0 ? null : m.Owner.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [.. m.Members.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture))], m.By, m.Changed)).ToList();
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var tmp = Path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, new FileShape(1, rows), Json);
                fs.Flush(flushToDisk: true);  // on disk before the move: a crash leaves the old file or the new one, never an empty one
            }
            File.Move(tmp, Path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var why = $"Kiln's base members file {Path} could not be written ({e.Message}): nothing changed";
            Backend.Current.Log(0, LogLevel.Warn, "kiln.bases: " + why);
            return why;
        }
    }
}
