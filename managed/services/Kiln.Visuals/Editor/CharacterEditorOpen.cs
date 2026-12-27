// SPDX-License-Identifier: MIT
// Opening the game's barber screen from a mod (1.0, KILNX037), on the client for the player at it. kiln.character_editor v2
// makes the call the barber's dialogue makes and answers with one event per request; this file turns that into a task and
// remembers which mod a screen belongs to. A server's way to a player's client: CharacterEditorOpenNet.cs.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Kiln;

/// <summary>Why the barber screen did not open (<see cref="CharacterEditorOpenResult.Refusal"/>). Since 1.0
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum CharacterEditorOpenRefusal
{
    /// <summary>Not refused: the game shows the screen.</summary>
    None = 0,

    /// <summary>The player is in no game world (the main menu, loading), or it ended before the screen showed.</summary>
    NotInWorld = 1,

    /// <summary>The HUD stayed hidden for at least 30 UI frames and one second.</summary>
    HudHidden = 2,

    /// <summary>Another screen stayed open for at least 30 UI frames and one second. This includes the inventory, map,
    /// dialogue, chat and the barber screen itself.</summary>
    AnotherScreen = 3,

    /// <summary>The game could not queue the command or the page did not appear after at least 30 UI frames and one second.</summary>
    NotSeen = 4,

    /// <summary>Another request is waiting or the event queue has no room for another answer.</summary>
    Busy = 5,

    /// <summary>Kiln cannot open the screen on that player's game: a game build Kiln has not checked, or a hook that was refused
    /// or failed. <see cref="CharacterEditorOpenResult.Reason"/> says which.</summary>
    Unavailable = 6,

    /// <summary>The player is dead.</summary>
    Dead = 7,

    /// <summary>The server cannot ask that player's game: it has no Kiln, a Kiln older than 1.0, or is still joining.</summary>
    NoKiln = 8,

    /// <summary>The player's game did not answer: the player left, the server is stopping, or ten seconds went by. After the
    /// ten seconds the screen can still have opened.</summary>
    NoAnswer = 9,

    /// <summary>The calling mod unloaded before the request reached the game. This can happen when a timer fires or
    /// an await resumes after unload.</summary>
    ModUnloaded = 64,
}

/// <summary>What <see cref="CharacterEditor.Open(CancellationToken)"/> or
/// <see cref="CharacterEditor.Open(EntityId, CancellationToken)"/> did: <see cref="Opened"/> when the game shows the barber
/// screen, else <see cref="Refusal"/> and <see cref="Reason"/> say why not. For a remote player this is the client's
/// unverified report. Since 1.0 (experimental).</summary>
/// <param name="Player">The player whose game was asked; <see cref="EntityId.None"/> for the player's own request outside a
/// world.</param>
/// <param name="Refusal">Why it did not open; <see cref="CharacterEditorOpenRefusal.None"/> when it did.</param>
/// <param name="Message">The refusal in words; empty when it opened.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record CharacterEditorOpenResult(EntityId Player, CharacterEditorOpenRefusal Refusal, string Message) : IKilnResult
{
    /// <summary>True when the game shows the screen.</summary>
    public bool Opened => Refusal == CharacterEditorOpenRefusal.None;

    /// <summary>True when the game shows the screen (the same as <see cref="Opened"/>).</summary>
    public bool Ok => Opened;

    /// <summary>Why it did not open, in words; null when <see cref="Ok"/>.</summary>
    public string? Reason => Ok ? null : Message.Length > 0 ? Message : Refusal.ToString();

    /// <summary>The outcome in one line, for a log.</summary>
    public override string ToString() => Opened ? "barber screen: opened" : $"barber screen: not opened ({Refusal}): {Reason}";
}

/// <summary>The requests of this client: a request's id and its events are matched under
/// <see cref="CharacterEditorRuntime.Gate"/>, which is held over the native call too, so no event can come before its
/// request is known.</summary>
internal static class CharacterEditorOpening
{
    private const int Ok = 0, ErrRevoked = 6;

    internal sealed class Request(ulong owner, string opener, EntityId player, Action<CharacterEditorOpenResult>? done = null)
    {
        public readonly ulong Owner = owner;
        public readonly string Opener = opener;
        public readonly EntityId Player = player;
        public bool FromServer => done is not null;
        public readonly TaskCompletionSource<CharacterEditorOpenResult> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ulong Id;
        private CancellationTokenRegistration _registration;

        public void End(CharacterEditorOpenRefusal why, string message)
        {
            var result = new CharacterEditorOpenResult(Player, why, why == CharacterEditorOpenRefusal.None ? "" : message);
            if (!Tcs.TrySetResult(result)) return;
            _registration.Unregister();
            done?.Invoke(result);
        }

        public void Cancel(CancellationToken ct = default)
        {
            if (Tcs.TrySetCanceled(ct)) _registration.Unregister();
        }

        /// <summary>Calls <paramref name="cancel"/> when the token is canceled, until the request has ended.</summary>
        public void Watch(CancellationToken ct, Action cancel)
        {
            if (!ct.CanBeCanceled) return;
            _registration = ct.Register(cancel);
            if (Tcs.Task.IsCompleted) _registration.Unregister();
        }
    }

    private static readonly Dictionary<ulong, Request> Requests = [];
    // The mod a request's screen belongs to, from the request until its refusal or its screen's close: the mod itself can be
    // gone by then.
    private static readonly Dictionary<ulong, string> Openers = [];
    private static string? _openedBy;

    internal static int Waiting { get { lock (CharacterEditorRuntime.Gate) return Requests.Count; } }
    internal static int Remembered { get { lock (CharacterEditorRuntime.Gate) return Openers.Count; } }

    // ---- What CharacterEditor calls ----

    internal static bool CanOpen(out string why)
    {
        CharacterEditorRuntime.EnsureStarted();
        var host = CharacterEditorRuntime.Host;
        why = host.IsDedicatedServer ? "a dedicated server draws no screens: open it for a player with CharacterEditor.Open(player)"
            : !host.NativeAvailable ? "kiln.character_editor is not here"
            : host.OpenAvailable ? ""
            : Capabilities.Get(CharacterEditor.OpenCapability) is { State: not CapabilityState.Available, ReasonText.Length: > 0 } row
                ? row.ReasonText
                : "this Kiln core or this game build cannot open the barber screen";
        return why.Length == 0;
    }

    internal static string? CurrentOpener()
    {
        return CharacterEditorRuntime.CurrentMode() == CharacterEditorMode.Barber ? EventOpener() : null;
    }

    // Use the events in order. The live game may already have closed the screen when we dispatch a tab change.
    internal static string? EventOpener()
    {
        lock (CharacterEditorRuntime.Gate) return _openedBy;
    }

    internal static Task<CharacterEditorOpenResult> Open(Assembly caller, CancellationToken ct)
    {
        const string api = "CharacterEditor.Open";
        if (!ModContext.TryCaller(api, caller, out _)) return Unloaded(EntityId.None);
        CharacterEditorRuntime.RequireClientSide(api);
        CharacterEditorRuntime.EnsureStarted();
        var owner = CharacterEditorRuntime.RequireOwner(api, caller, out var mod);
        if (CharacterEditorRuntime.Unloaded(api, mod) || !CharacterEditorRuntime.WatchMod(mod)) return Unloaded(EntityId.None);
        return Open(mod, owner, CharacterEditorRuntime.Host.LocalPlayer, ct);
    }

    /// <summary>For the player at this game: their own mod's request, or a hosting player's server mod's.</summary>
    internal static Task<CharacterEditorOpenResult> Open(ModContext? mod, ulong owner, EntityId player, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<CharacterEditorOpenResult>(ct);
        var request = new Request(owner, OpenerOf(mod), player);
        Ask(request, mod, ct);
        request.Watch(ct, () => Cancel(request, ct));
        if (mod is { Gone: true }) OnOwnerUnloaded(owner);  // the unload ran while the request was made
        return request.Tcs.Task;
    }

    internal static Task<CharacterEditorOpenResult> Unloaded(EntityId player) => Task.FromResult(new CharacterEditorOpenResult(player,
        CharacterEditorOpenRefusal.ModUnloaded, "the mod that asked has unloaded"));

    internal static string OpenerOf(ModContext? mod) => mod?.Info.Id is { Length: > 0 } id ? id : "unknown";

    // ---- The request ----

    internal static void Ask(Request request, ModContext? mod = null, CancellationToken ct = default)
    {
        var host = CharacterEditorRuntime.Host;
        if (!CanOpen(out var why))
        {
            request.End(CharacterEditorOpenRefusal.Unavailable, why);
            return;
        }
        if (host.IsDead(host.LocalPlayer))
        {
            request.End(CharacterEditorOpenRefusal.Dead, Words(CharacterEditorOpenRefusal.Dead));
            return;
        }
        int rc;
        lock (CharacterEditorRuntime.Gate)
        {
            if (ct.IsCancellationRequested)
            {
                request.Cancel(ct);
                return;
            }
            rc = mod is { Gone: true } ? ErrRevoked : host.Open(request.Owner, out request.Id);
            if (rc == Ok)
            {
                Requests[request.Id] = request;
                Openers[request.Id] = request.Opener;
            }
        }
        if (rc == ErrRevoked) request.End(CharacterEditorOpenRefusal.ModUnloaded, "the mod that asked has unloaded");
        else if (rc == VisualsNative.ErrBufferTooSmall)
            request.End(CharacterEditorOpenRefusal.Busy, Words(CharacterEditorOpenRefusal.Busy));
        else if (rc != Ok)
            request.End(CharacterEditorOpenRefusal.Unavailable, CanOpen(out why) ? $"kiln.character_editor refused the request ({rc})" : why);
    }

    /// <summary>The token was canceled: taken back unless the game was asked already; then the game's answer ends it.</summary>
    private static void Cancel(Request request, CancellationToken ct)
    {
        lock (CharacterEditorRuntime.Gate)
        {
            if (!Requests.ContainsKey(request.Id) || CharacterEditorRuntime.Host.CancelOpen(request.Owner, request.Id) != Ok) return;
            Requests.Remove(request.Id);
            Openers.Remove(request.Id);
        }
        request.Cancel(ct);
    }

    internal static void OnOwnerUnloaded(ulong owner)
    {
        Withdraw(r => r.Owner == owner);
        CharacterEditorOpenNet.OnOwnerUnloaded(owner);
    }

    internal static void OnClientDisconnected() => Withdraw(static r => r.FromServer);

    private static void Withdraw(Func<Request, bool> matches)
    {
        List<Request>? gone = null;
        lock (CharacterEditorRuntime.Gate)
        {
            foreach (var request in Requests.Values)
                if (matches(request)) (gone ??= []).Add(request);
            foreach (var request in gone ?? [])
            {
                Requests.Remove(request.Id);
                // Asked already: its screen can still show, and then says whose it was.
                if (CharacterEditorRuntime.Host.CancelOpen(request.Owner, request.Id) == Ok) Openers.Remove(request.Id);
            }
        }
        foreach (var request in gone ?? []) request.Cancel();
    }

    // ---- kiln.character_editor's events (CharacterEditorRuntime.Pump) ----

    /// <summary>The barber screen opened: who opened it, null for the game's own way (id 0).</summary>
    internal static string? OnOpened(ulong id)
    {
        lock (CharacterEditorRuntime.Gate) return _openedBy = NameLocked(id);
    }

    internal static string? OnClosed(ulong id)
    {
        lock (CharacterEditorRuntime.Gate)
        {
            var name = NameLocked(id);
            _openedBy = null;
            Openers.Remove(id);
            return name;
        }
    }

    private static string? NameLocked(ulong id) => id == 0 ? null : Openers.GetValueOrDefault(id, "unknown");

    internal static void OnResult(ulong id, uint result)
    {
        Request? request;
        lock (CharacterEditorRuntime.Gate)
        {
            Requests.Remove(id, out request);
            if (result != CharacterEditorNative.OpenShown) Openers.Remove(id);
        }
        // A number a newer core added is a refusal this Kiln has no name for.
        var why = result is <= CharacterEditorNative.OpenUnavailable or (uint)CharacterEditorOpenRefusal.ModUnloaded
            ? (CharacterEditorOpenRefusal)result : CharacterEditorOpenRefusal.NotSeen;
        request?.End(why, why == CharacterEditorOpenRefusal.Unavailable && !CanOpen(out var text) ? text : Words(why));
    }

    internal static string Words(CharacterEditorOpenRefusal why) => why switch
    {
        CharacterEditorOpenRefusal.None => "",
        CharacterEditorOpenRefusal.NotInWorld => "the player is in no game world",
        CharacterEditorOpenRefusal.HudHidden => "the player has hidden the game's HUD",
        CharacterEditorOpenRefusal.AnotherScreen => "another screen is open",
        CharacterEditorOpenRefusal.NotSeen => "the game did not draw the barber screen",
        CharacterEditorOpenRefusal.Busy => "the barber screen has a pending request or its event queue is full",
        CharacterEditorOpenRefusal.Dead => "the player is dead",
        CharacterEditorOpenRefusal.NoKiln => "the player's game has no Kiln 1.0, or is still joining",
        CharacterEditorOpenRefusal.NoAnswer => "the player's game did not answer",
        CharacterEditorOpenRefusal.ModUnloaded => "the mod that asked has unloaded",
        _ => "the barber screen cannot be opened on the player's game",
    };

    internal static void ResetForTests()
    {
        Requests.Clear();
        Openers.Clear();
        _openedBy = null;
        CharacterEditorOpenNet.ResetForTests();
    }
}
