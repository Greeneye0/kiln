// SPDX-License-Identifier: MIT
// Ui.Confirm (0.2.0-dev.32.2, EMBER #14c step 3): a mod's yes/no question in the game's own confirmation dialog, over
// kiln-core's kiln.ui.confirm v1 (native/core/abi/services/kiln_ui_confirm.h, ui_native_confirm.cpp). kiln-core draws
// one question at a time inside the game's UI frame and calls back once per question on the game's UI thread after the
// frame; this file turns that into a Task<bool> completed from there: through Client.Post in a world (before the client
// world's next step), through Kiln.Ui's UI dispatcher (after the next UI frame) in the main menu.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

public static partial class Ui
{
    /// <summary>The game's own confirmation dialog for a mod's question (<see cref="Confirm"/>). Since 0.2.0-dev.32.2.</summary>
    public const string ConfirmCapability = "ui.confirm";

    /// <summary>The game's own confirmation dialog can ask the player now (capability <c>ui.confirm</c>): a game client
    /// on the build Kiln measured the dialog on, every signature resolved, kiln.ui's game-UI integration on, Kiln's two
    /// hooks installed or queued for the next post-frame UI tick, and no fault since. The first read only schedules
    /// installation; it never patches on the caller's thread. <see cref="ConfirmUnavailableReason"/> says why not.
    /// Any thread. Since 0.2.0-dev.32.2.</summary>
    // its true answer is kiln-core's: the native status needs the row ui.confirm available (the analyzers' guard table)
    [AnyThread, CapabilityGuard(ConfirmCapability)]
    public static bool CanConfirm => UiConfirm.Status(out _);

    /// <summary>Why <see cref="CanConfirm"/> is false, in plain words; empty when it is true. Any thread.
    /// Since 0.2.0-dev.32.2.</summary>
    [AnyThread]
    public static string ConfirmUnavailableReason => UiConfirm.Status(out var why) ? "" : why;

    /// <summary>Asks the player a yes/no question in the game's own confirmation dialog (the window the game uses for
    /// its destructive questions), drawn by the game: its look, mouse, keyboard and controller input. The texts are
    /// literal (not localization keys); localize them yourself. Completes with <c>true</c> for the first button
    /// (<paramref name="yes"/>) and <c>false</c> for the second (<paramref name="no"/>) or the game's back/close.
    /// <para>One question shows at a time; the others wait in order (at most 64 waiting, every mod together). A question
    /// waits while the game shows a confirmation of its own. It stays across a world change (the main menu draws it
    /// too): cancel it when it no longer applies. Canceling <paramref name="cancellationToken"/> takes the question off
    /// the screen and cancels the task (<see cref="TaskCanceledException"/>); an answer that came first wins. A late call
    /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) asks nothing and completes
    /// at once with <c>false</c>, as for the second button (since 1.0). Unloading the mod cancels its questions.</para>
    /// <para>Completion: the task completes on the game's main thread, never inside the game's drawing: in a world
    /// through <c>Client.Post</c> (before the client world's next step), in the main menu after the next UI frame. Its
    /// continuations run asynchronously: an <c>await</c> resumes on the caller's synchronization context (the client
    /// thread's after <c>Client.Post</c> or <c>Client.Tick</c>, the mod's scheduler in a server tick); without one, or
    /// with <c>ConfigureAwait(false)</c>, it resumes on a thread-pool thread, which is no tick thread: hop back with
    /// <c>Client.Post</c> before touching the game.</para>
    /// <para>While Kiln's menu or a full-screen Kiln screen is open when you ask, Kiln shows the question in its own
    /// confirmation there instead (the game's dialog would be hidden under it), with <paramref name="no"/> focused; the
    /// answers, cancellation, completion and the limit of 64 waiting are the same. Closing Kiln's menu or that screen while
    /// the question waits or shows answers <c>false</c>, as the game's back/close does. Kiln's menu never opens over the
    /// game's dialog: asked to open while a question shows or waits there, it opens right after the answer.</para>
    /// <para>The question is a wish of this client, never authority: a server half checks whatever the answer
    /// triggers.</para>
    /// <para>Since 0.2.0-dev.32.2.</para></summary>
    /// <param name="title">The dialog's title; may be empty. UTF-8, at most 4096 bytes, no NUL.</param>
    /// <param name="body">The question's text; may be empty. UTF-8, at most 4096 bytes, no NUL.</param>
    /// <param name="yes">The first button's caption (the answer true); not empty. At most 4096 UTF-8 bytes, no NUL.</param>
    /// <param name="no">The second button's caption (the answer false); not empty. At most 4096 UTF-8 bytes, no NUL.</param>
    /// <param name="cancellationToken">Takes the question away and cancels the task.</param>
    /// <returns>The player's answer: true = <paramref name="yes"/>, false = <paramref name="no"/> or back/close.</returns>
    /// <exception cref="ArgumentNullException">A text is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="yes"/> or <paramref name="no"/> is empty, or a text holds a
    /// NUL or is over 4096 UTF-8 bytes.</exception>
    /// <exception cref="KilnUnavailableException">The dialog is not available here (<see cref="ConfirmUnavailableReason"/>:
    /// a dedicated server, another game build, a hook refused). The task faults with it too when the game's renderer
    /// faulted while the question was open (the dialog is then off for the session).</exception>
    /// <exception cref="InvalidOperationException">64 questions wait already, the mod's text budget refused a text, or
    /// the mod is unloading.</exception>
    [ClientOnly, AnyThread, RequiresCapability(ConfirmCapability)]
    public static Task<bool> Confirm(string title, string body, string yes, string no,
        CancellationToken cancellationToken = default) =>
        UiConfirm.Ask(title, body, yes, no, cancellationToken);
}

internal static unsafe class UiConfirm
{
    internal const string Service = "kiln.ui.confirm";
    internal const uint Version = 1;
    internal const int TextMax = 4096, ReasonBytes = 192;
    internal const uint Yes = 1, No = 2, Cancelled = 3, Unavailable = 4, Failed = 5;
    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, ErrUnavailable = 3, BufferTooSmall = 5, Revoked = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStatus
    {
        public uint Size, Available, Waiting, Showing;
        public fixed byte Reason[ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Result
    {
        public uint Size, Status;
        public ulong Id;
        public fixed byte Reason[ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStatus*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, NativeStr, NativeStr, NativeStr,
            delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Request;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Cancel;
    }

    private static Lazy<nint> _address = new(Find);
    private static nint Find()
    {
        try { return (nint)Services.Get<Table>(Service, Version); }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or DllNotFoundException) { return 0; }
    }

    internal static Table* T
    {
        get
        {
            var t = (Table*)Volatile.Read(ref _address).Value;
            return t != null && t->Header.Version >= Version && t->Header.Size >= sizeof(Table) && t->GetStatus != null &&
                t->Request != null && t->Cancel != null ? t : null;
        }
    }

    internal const string NoService = "kiln.ui.confirm is not here: a dedicated server, or a kiln-core older than 0.2.0-dev.32.2";

    /// <summary>The native status (schedules hooks on the next post-frame UI tick): available, else why not.</summary>
    internal static bool Status(out string why)
    {
        var t = T;
        if (t == null) { why = NoService; return false; }
        NativeStatus s = default;
        s.Size = (uint)sizeof(NativeStatus);
        if (t->GetStatus(&s) != Ok) { why = "kiln.ui.confirm did not answer its status"; return false; }
        why = s.Available != 0 ? "" : Text(s.Reason);
        if (s.Available == 0 && why.Length == 0) why = "kiln.ui.confirm is not available";
        return s.Available != 0;
    }

    private static string Text(byte* p)
    {
        var n = 0;
        while (n < ReasonBytes && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }

    // ---- questions ----

    private sealed class Pending(ModContext? mod, ulong owner)
    {
        public readonly ModContext? Mod = mod;
        public readonly ulong Owner = owner;
        public readonly TaskCompletionSource<bool> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ulong NativeId;
        public ConfirmRequest? Panel;  // Kiln's ConfirmPanel presents it (a Kiln surface was open when asked): never the game's dialog
        public bool Native;  // asked in the game's dialog: until its answer, the Kiln shell does not open over it
        public bool Answered;  // native answer claimed; keep tracking until the dispatcher completes or the mod unloads
        public CancellationTokenRegistration Registration;
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<long, Pending> Pendings = new();
    private static long _next;

    /// <summary>Questions this process has open (tests).</summary>
    internal static int Open { get { lock (Lock) return Pendings.Count; } }

    /// <summary>Where a native answer completes its task (seams for tests): in a world, before the client world's next
    /// step (Client.Post); else after the next UI frame (Kiln.Ui's UI dispatcher).</summary>
    internal static Func<bool> InWorld = static () => Client.InGame;
    internal static Action<Action> PostToClient = static work => Client.Post(work);
    internal static Action<Action> PostToUi = static work => UiKeyDispatch.Post(work, release: true);

    private static void CheckText(string text, string name, bool mayBeEmpty)
    {
        ArgumentNullException.ThrowIfNull(text, name);
        if (!mayBeEmpty && text.Length == 0) throw new ArgumentException($"{name} must not be empty", name);
        if (text.Contains('\0')) throw new ArgumentException($"{name} must not contain NUL", name);
        if (Encoding.UTF8.GetByteCount(text) > TextMax) throw new ArgumentException($"{name} is over {TextMax} UTF-8 bytes", name);
    }

    internal static Task<bool> Ask(string title, string body, string yes, string no, CancellationToken ct)
    {
        CheckText(title, nameof(title), true);
        CheckText(body, nameof(body), true);
        CheckText(yes, nameof(yes), false);
        CheckText(no, nameof(no), false);
        if (ct.IsCancellationRequested) return Task.FromCanceled<bool>(ct);
        // a late call asks nothing, not even as Kiln's own, and answers false (no): an await of it never throws
        if (!UiModCalls.TryCaller("Ui.Confirm", out var mod)) return Task.FromResult(false);
        UiModCalls.RequireAlive(mod);
        var t = T;
        if (t == null) throw new KilnUnavailableException(Ui.ConfirmCapability, NoService);
        UiModCalls.Watch(mod);  // unload cancels its questions (UiEngine.Retire -> RemoveOwnedBy)
        var owner = UiValueBridge.OwnerOf(mod);
        var key = Interlocked.Increment(ref _next);
        var p = new Pending(mod, owner);
        lock (Lock)
        {
            UiModCalls.RequireAlive(mod);
            Pendings[key] = p;  // before the native call: its done() may come at the next UI frame
        }
        ulong id = 0;
        int rc = Ok;
        bool panel;
        try
        {
            // one presenter per question, chosen here and only here (PLAN 5.2): while Kiln's shell or a full-screen Kiln
            // screen is open, Kiln's own ConfirmPanel asks (the game's dialog would be hidden under the overlay) and the
            // native request is never made; else the game's dialog. A full panel refuses as the game's dialog does.
            panel = Present(key, p, title, body, yes, no);
            if (!panel)
            {
                lock (Lock) p.Native = true;  // before the request: the dialog may show at the next UI frame
                rc = t->Request(owner, Utf8.Of(title), Utf8.Of(body), Utf8.Of(yes), Utf8.Of(no), &OnDone, (void*)key, &id);
            }
        }
        catch
        {
            lock (Lock) Pendings.Remove(key);
            ReleaseShell();
            throw;
        }
        if (!panel && (rc != Ok || id == 0))
        {
            lock (Lock) Pendings.Remove(key);
            ReleaseShell();
            switch (rc)
            {
                case ErrUnavailable:
                    Status(out var why);
                    throw new KilnUnavailableException(Ui.ConfirmCapability, why.Length > 0 ? why : "kiln.ui.confirm is not available");
                case InvalidArgument:
                    throw new ArgumentException("kiln.ui.confirm refused the question's texts (UTF-8, at most 4096 bytes each, no NUL; yes and no not empty)");
                case BufferTooSmall:
                    throw new InvalidOperationException("Ui.Confirm refused: 64 questions wait already, or the mod's text budget or rate refused a text (kiln.log names a refused text)");
                case Revoked:
                    UiModCalls.Refuse(mod);
                    return Task.FromResult(false);
                default:
                    throw new InvalidOperationException($"Ui.Confirm: kiln.ui.confirm refused the question ({rc})");
            }
        }
        bool retired;
        lock (Lock)
        {
            p.NativeId = id;
            retired = !Pendings.ContainsKey(key);
        }
        if (retired)
        {
            // Unload can remove the pending while Request is still returning its id. Retire could not cancel id 0;
            // now that the id exists, close the native question as well (an already delivered answer is NOT_FOUND).
            // (The panel's question: RemoveOwnedBy withdrew it.)
            if (id != 0) t->Cancel(owner, id);
            return p.Tcs.Task;
        }
        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(static state =>
            {
                var (k, token) = ((long, CancellationToken))state!;
                Cancel(k, token);
            }, (key, ct));
            bool finished;
            lock (Lock)
            {
                finished = !Pendings.ContainsKey(key) || p.Answered;
                if (!finished) p.Registration = registration;
            }
            // done(), cancellation or unload may have won before Register returned. Do not leave its registration
            // attached to the caller's token after the pending has stopped observing cancellation.
            if (finished) registration.Dispose();
        }
        if (mod is { Alive: false }) RemoveOwnedBy(mod);  // unload raced the question: never an orphan
        return p.Tcs.Task;
    }

    /// <summary>Hands the question to Kiln's ConfirmPanel when a Kiln surface is open now (true: the panel answers it, or
    /// unload already retired it). False: the game's dialog asks. Throws InvalidOperationException when the panel has
    /// <see cref="ConfirmPanel.MaxWaiting"/> waiting (the caller drops the pending).</summary>
    private static bool Present(long key, Pending p, string title, string body, string yes, string no)
    {
        if (!ConfirmPanel.SurfaceOpen) return false;  // the common case: no Kiln surface, nothing built
        var request = new ConfirmRequest(ConfirmQuestion.FromMod(title, body, yes, no, ModName(p.Mod)), act => PanelAnswered(key, act));
        lock (Lock)
        {
            if (!Pendings.ContainsKey(key)) return true;  // unload won: the retired path
            p.Panel = request;  // before it can be shown: cancellation and unload withdraw it
        }
        if (ConfirmPanel.TryPresent(request)) return true;
        lock (Lock)
        {
            p.Panel = null;
            // refused because unload withdrew it meanwhile, not because no Kiln surface is open: the retired path, never a
            // game dialog for a question nobody waits for
            if (!Pendings.ContainsKey(key)) return true;
        }
        return false;
    }

    // the caption's mod name: its display name, never its id
    private static string? ModName(ModContext? mod) =>
        mod is { Info: { } i } && !string.IsNullOrWhiteSpace(i.Name) && !string.Equals(i.Name, i.Id, StringComparison.Ordinal) ? i.Name : null;

    /// <summary>The panel's answer (render thread, after the shell's frame): completed like a native answer.</summary>
    private static void PanelAnswered(long key, bool yes)
    {
        Pending? p;
        lock (Lock)
        {
            if (!Pendings.TryGetValue(key, out p) || p.Answered) return;  // canceled, unloaded or answered first
            p.Answered = true;
        }
        p.Registration.Dispose();
        Complete(key, p, yes ? Yes : No, "");
    }

    /// <summary>The token was canceled: the question comes off the screen and the task is canceled now.</summary>
    private static void Cancel(long key, CancellationToken ct)
    {
        Pending? p;
        lock (Lock)
        {
            if (!Pendings.TryGetValue(key, out p) || p.Answered) return;  // answered first
        }
        var t = T;
        // NOT_FOUND also means the native answer has arrived and done() is queued for the post-frame tick. Do not
        // turn that answer into cancellation just because its managed callback has not run yet.
        if (t != null && p.NativeId != 0 && t->Cancel(p.Owner, p.NativeId) == NotFound) return;
        // the panel's question: an answer it already gave wins (its completion is on its way)
        if (p.Panel is { } panel && !panel.Withdraw()) return;
        lock (Lock)
        {
            if (p.Answered || !Pendings.Remove(key)) return;  // done() won while native cancel was running
        }
        ReleaseShell();
        p.Tcs.TrySetCanceled(ct);
    }

    /// <summary>Unload: the mod's questions come off the screen and their tasks are canceled.</summary>
    internal static void RemoveOwnedBy(ModContext mod)
    {
        List<Pending> gone = [];
        lock (Lock)
        {
            foreach (var (k, p) in Pendings.ToArray())
                if (ReferenceEquals(p.Mod, mod)) { Pendings.Remove(k); gone.Add(p); }
        }
        var t = T;
        foreach (var p in gone)
        {
            if (t != null && p.NativeId != 0) t->Cancel(p.Owner, p.NativeId);
            p.Panel?.Withdraw();
            p.Registration.Dispose();
            p.Tcs.TrySetCanceled();
        }
        if (gone.Count > 0) ReleaseShell();
    }

    /// <summary>kiln-core's end of a question: on the game's UI thread after a UI frame, once.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(Result* r, void* user)
    {
        try
        {
            if (r == null || r->Size < sizeof(Result)) return;
            var key = (long)user;
            Pending? p;
            lock (Lock)
            {
                if (!Pendings.TryGetValue(key, out p) || p.Answered) return;  // canceled, unloaded or answered first
                p.Answered = true;  // token cancellation loses now, but unload still owns this task until completion
            }
            ReleaseShell();  // the game's dialog closed (done() comes after its frame): a shell that waited opens now
            var status = r->Status;
            var why = Text(r->Reason);
            p.Registration.Dispose();
            Complete(key, p, status, why);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"Ui.Confirm: an answer could not be delivered: {e}");
        }
    }

    private static void Complete(long key, Pending p, uint status, string why)
    {
        Action work = () =>
        {
            lock (Lock)
            {
                if (!Pendings.Remove(key)) return;  // unloaded, or the other dispatcher completed first
                if (p.Mod is { Alive: false } || status == Cancelled) p.Tcs.TrySetCanceled();
                else if (status == Yes) p.Tcs.TrySetResult(true);
                else if (status == No) p.Tcs.TrySetResult(false);
                else p.Tcs.TrySetException(new KilnUnavailableException(Ui.ConfirmCapability,
                    why.Length > 0 ? why : status == Failed ? "the game's confirmation dialog faulted" : "kiln.ui.confirm went unavailable"));
            }
        };
        if (InWorld())
        {
            PostToClient(work);
            // a world that ends before its next step keeps Client.Post's work waiting for the next world: out of the
            // world, a UI frame completes it instead (each completion is a TrySet: the first one wins)
            PostToUi(() => WhenOutOfWorld(p, work));
        }
        else PostToUi(work);
    }

    private static void WhenOutOfWorld(Pending p, Action work)
    {
        if (p.Tcs.Task.IsCompleted) return;
        if (!InWorld()) work();
        else PostToUi(() => WhenOutOfWorld(p, work));
    }

    // ---- the Kiln shell and the game's dialog (PLAN.md 5.2: the shell does not open over the game's confirmation) ----

    private static bool _shellWaits;  // under Lock: the shell's opening waits for the game's dialog; kiln.ui's menu opens after it
    private static bool _pageLeft;    // under Lock: the game's main-menu page was left for it (once)

    /// <summary>A question of Ui.Confirm is in the game's dialog (shown, or waiting its turn there): asked and its answer not
    /// come. Any thread.</summary>
    internal static bool GameDialogUp { get { lock (Lock) return GameDialogUpLocked(); } }

    private static bool GameDialogUpLocked()
    {
        foreach (var p in Pendings.Values)
            if (p.Native && !p.Answered) return true;
        return false;
    }

    /// <summary>The Kiln shell is about to open (render thread, KilnShell's GameDialogHolds): true keeps it closed while the
    /// game's dialog is up. The input goes back to the game so the player can answer (kiln.ui's menu closed; the game's
    /// main-menu page left, once), and kiln.ui's menu opens again right after the last answer (<see cref="ReleaseShell"/>),
    /// where the shell takes the section, target or F9 request it was opened with.</summary>
    internal static bool HoldShell(MenuHost host)
    {
        bool leave;
        lock (Lock)
        {
            if (!GameDialogUpLocked()) return false;
            _shellWaits = true;
            leave = host == MenuHost.GamePage && !_pageLeft;
            if (leave) _pageLeft = true;
        }
        if (host != MenuHost.GamePage) Ui.MenuOpen = false;  // also again after another Insert while it waits
        else if (leave) GamePageHost.Leave();
        return true;
    }

    /// <summary>A question of the game's dialog ended (answered, canceled, refused, unloaded): a shell that waited for the
    /// dialog opens now, once none is left there. Any thread.</summary>
    private static void ReleaseShell()
    {
        lock (Lock)
        {
            if (!_shellWaits || GameDialogUpLocked()) return;
            _shellWaits = _pageLeft = false;
        }
        Ui.MenuOpen = true;
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Pendings.Clear();
            _shellWaits = _pageLeft = false;
        }
        Volatile.Write(ref _address, new Lazy<nint>(Find));
        InWorld = static () => Client.InGame;
        PostToClient = static work => Client.Post(work);
        PostToUi = static work => UiKeyDispatch.Post(work, release: true);
    }
}

internal static partial class KilnShell
{
    // the shell's opening waits for Ui.Confirm's game dialog (UiConfirm.HoldShell); never a fault that turns the shell off
    static partial void GameDialogHolds(MenuHost host, ref bool hold)
    {
        try { hold = UiConfirm.HoldShell(host); }
        catch (Exception e) { UiEngine.Log(LogLevel.Error, "Ui.Confirm: the Kiln menu's wait for the game's dialog failed: " + e.Message); }
    }
}
