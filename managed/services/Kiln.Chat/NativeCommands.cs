// SPDX-License-Identifier: MIT
// Commands that native owners declare through kiln.chat.commands (kiln-emf: its mods' commands), mirrored into the managed
// registry (Commands) so they are ordinary commands: /help, Describe, the command index, the console folder, kilnctl cmd
// and the permission nodes see them. The native table keeps the declarations and runs the owner's function; this side owns
// the names, the permission rule and the run's lifetime.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
namespace Kiln;

/// <summary>A command a native owner declared (a copy of the native declaration).</summary>
internal sealed record NativeCommand(ulong Owner, string OwnerId, string Name, string Description, string Usage, bool Players);

/// <summary>What a native owner's function is told about a run.</summary>
internal sealed record NativeCommandRun(ulong Id, NativeCommand Command, CommandSourceKind Source, uint Entity, ulong Account,
    bool Admin, string Args);

internal static unsafe class NativeCommands
{
    private const string ServiceName = "kiln.chat.commands";
    private const uint PlayersFlag = 1, KnownFlags = 1;
    private const uint ReplyLine = 0, ReplyDone = 1, ReplyRefused = 2, ReplyFailed = 3;
    private const int NotFound = 2, Unavailable = 3, WrongThread = 4, Revoked = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Str { public byte* Ptr; public nuint Len; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Declaration { public uint Size, Flags; public ulong Owner; public Str OwnerId, Name, Description, Usage; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Request { public uint Size, Source, Entity, Admin; public ulong Account; public Str Name, Args; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Reply { public uint Size, Kind; public Str Text; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public nint Set, Remove;
        public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<Declaration*, void*, void>, void*, ulong*, int> Visit;
        public delegate* unmanaged[Cdecl]<ulong, Str, Request*, delegate* unmanaged[Cdecl]<Reply*, void*, void>, void*, int> Dispatch;
    }

    /// <summary>Tests: the declarations (and their revision) instead of the native table's.</summary>
    internal static Func<(ulong Revision, IReadOnlyList<NativeCommand> Commands)>? SnapshotOverride;
    /// <summary>Tests: runs a native command instead of the table's dispatch; returns the native result code. The test
    /// answers with <see cref="Answer"/> (now or later).</summary>
    internal static Func<NativeCommandRun, int>? DispatchOverride;
    /// <summary>How long a run may take to end before the sender is told it did not answer.</summary>
    internal static TimeSpan RunTimeout = TimeSpan.FromSeconds(30);
    /// <summary>The time the runs' deadlines are read against (tests move it).</summary>
    internal static Func<long> Now = static () => Stopwatch.GetTimestamp();

    private static Table* T => Services.Get<Table>(ServiceName, 1);

    private sealed class Mirrored(NativeCommand declared, CommandRegistration? registration)
    {
        public NativeCommand Declared { get; } = declared;
        public CommandRegistration? Registration { get; set; } = registration;
    }

    private sealed class Run(ulong id, CommandContext context, NativeCommand command, long deadline)
    {
        public ulong Id { get; } = id;
        public CommandContext Context { get; } = context;
        public NativeCommand Command { get; } = command;
        public long Deadline { get; } = deadline;
        public TaskCompletionSource Done { get; } = new();
        public int Queued;
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<(ulong Owner, string Name), Mirrored> Mirror = new();
    private static readonly Dictionary<ulong, Run> Runs = new();
    private static readonly Queue<Action> Posted = new();
    private static ulong _revision;
    private static long _seenVersion = -1;
    private static ulong _nextRun;
    private static bool _started;

    /// <summary>Starts the mirror: a service tick that reads the declarations when their revision moved, and the end of a
    /// world's runs. Idempotent.</summary>
    internal static void Start()
    {
        if (_started) return;
        _started = true;
        ServiceTick.Add("kiln.chat native commands", static (in TickInfo _) => Tick());
        Events.On<ServerStoppingEvent>(static _ => EndRuns("the world it was meant for is gone"));
    }

    internal static void ResetForTests()
    {
        List<Run> runs;
        lock (Lock)
        {
            Mirror.Clear();  // the registrations went with Commands.ResetForTests
            runs = [.. Runs.Values];
            Runs.Clear();
            Posted.Clear();
            _revision = 0;
            _seenVersion = -1;
            _started = false;  // the tick and the stop subscription went with ServiceTick.Reset and Events.Reset
        }
        foreach (var r in runs) r.Done.TrySetCanceled();
        SnapshotOverride = null;
        DispatchOverride = null;
        RunTimeout = TimeSpan.FromSeconds(30);
        Now = static () => Stopwatch.GetTimestamp();
    }

    // ---- reading the native table ----

    private sealed class CopyState { public readonly List<NativeCommand> Commands = []; public bool Failed; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Visit(Declaration* d, void* user)
    {
        // No managed exception crosses the C ABI. A failed copy invalidates the whole snapshot.
        var state = (CopyState)GCHandle.FromIntPtr((nint)user).Target!;
        try
        {
            if (d == null || d->Size < (uint)sizeof(Declaration)) { state.Failed = true; return; }
            state.Commands.Add(new(d->Owner, Text(d->OwnerId), Text(d->Name), Text(d->Description), Text(d->Usage), (d->Flags & PlayersFlag) != 0));
        }
        catch { state.Failed = true; }
    }

    private static string Text(Str s) => s.Len == 0 ? "" : Encoding.UTF8.GetString(s.Ptr, checked((int)s.Len));

    /// <summary>The declared commands with their revision; revision 0 when there is no table or it failed.</summary>
    internal static (ulong Revision, IReadOnlyList<NativeCommand> Commands) Snapshot()
    {
        if (SnapshotOverride is { } o) return o();
        var t = T;
        if (t == null || t->Visit == null) return (0, []);
        var state = new CopyState();
        var handle = GCHandle.Alloc(state);
        try
        {
            ulong rev = 0;
            return t->Visit(&Visit, (void*)GCHandle.ToIntPtr(handle), &rev) == 0 && !state.Failed ? (rev, state.Commands) : (0, []);
        }
        finally { handle.Free(); }
    }

    // The revision alone (a visit with no visitor): what the tick asks every step.
    private static ulong Revision()
    {
        if (SnapshotOverride is { } o) return o().Revision;
        var t = T;
        if (t == null || t->Visit == null) return 0;
        ulong rev = 0;
        return t->Visit(null, null, &rev) == 0 ? rev : 0;
    }

    // ---- mirroring ----

    internal static void Tick()
    {
        if (!Lifecycle.IsServerRunning) return;
        Drain();
        Expire();
        var rev = Revision();
        if (rev == 0) return;
        // Every server step comes here: nothing in the unchanged case allocates (HTR's machine is the floor).
        lock (Lock)
            if (rev == _revision && (Commands.Version == _seenVersion || !AnyRefusedLocked())) return;
        var (revision, commands) = Snapshot();
        if (revision == 0) return;
        Sync(commands);
        lock (Lock)
        {
            _revision = revision;
            _seenVersion = Commands.Version;
        }
    }

    // A declared name another command had: tried again when the commands change. Under Lock.
    private static bool AnyRefusedLocked()
    {
        foreach (var m in Mirror.Values)
            if (m.Registration is null) return true;
        return false;
    }

    /// <summary>Makes the managed registry match <paramref name="declared"/>: new commands are added, gone or changed ones
    /// removed, and a name another command has is refused with a log line and tried again when the commands change.</summary>
    internal static void Sync(IReadOnlyList<NativeCommand> declared)
    {
        var wanted = new Dictionary<(ulong, string), NativeCommand>();
        foreach (var c in declared) wanted[(c.Owner, c.Name.ToLowerInvariant())] = c;
        var gone = new List<Mirrored>();
        lock (Lock)
        {
            foreach (var (key, m) in Mirror.ToList())
                if (!wanted.TryGetValue(key, out var now) || now != m.Declared)
                {
                    Mirror.Remove(key);
                    gone.Add(m);
                }
        }
        foreach (var m in gone) m.Registration?.Dispose();
        foreach (var (key, c) in wanted)
        {
            Mirrored? known;
            lock (Lock) Mirror.TryGetValue(key, out known);
            if (known is { Registration: not null }) continue;
            var registration = TryAdd(c, known is null);
            lock (Lock)
            {
                if (known is null) Mirror[key] = new Mirrored(c, registration);
                else known.Registration = registration;
            }
        }
    }

    private static CommandRegistration? TryAdd(NativeCommand c, bool first)
    {
        try
        {
            return Commands.AddNative(Describe(c), Handler(c));
        }
        catch (InvalidOperationException e)
        {
            if (first)
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.chat: {Commands.Prefix}{c.Name} of {c.OwnerId} is not available: {e.Message}");
            return null;
        }
    }

    // The node is <owner>.command.<name>, as every command's: its owner part cut to what Kiln.Permissions takes (letters,
    // digits, _ - : in each dot-separated word, no empty word, 128 characters at most), so a native owner's odd name
    // ("a..b", ".x", "x.": kiln.chat.commands and EMF take them) never makes the check throw.
    internal static string NodeOf(NativeCommand c)
    {
        static string Clean(string s)
        {
            var b = new StringBuilder(s.Length);
            foreach (var ch in s.ToLowerInvariant())
            {
                if (ch == '.')
                {
                    if (b.Length > 0 && b[^1] != '.') b.Append('.');  // a dot only between two words
                }
                else b.Append(char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch is '_' or '-' or ':' ? ch : '_');
            }
            return b.ToString().TrimEnd('.');
        }
        var name = Clean(c.Name);
        if (name.Length == 0) name = "_";
        var owner = Clean(c.OwnerId);
        var tail = ".command." + name;
        if (owner.Length + tail.Length > 128) owner = owner[..Math.Max(1, 128 - tail.Length)].TrimEnd('.');
        return (owner.Length > 0 ? owner : "native") + tail;
    }

    private static CommandInfo Describe(NativeCommand c)
    {
        var name = c.Name.ToLowerInvariant();
        return new CommandInfo(name, [], c.Usage, c.Description, c.Players ? CommandPermission.Everyone : CommandPermission.Admin, c.OwnerId)
        {
            PermissionNode = NodeOf(c),
            UsageLines = [(name + " " + c.Usage).TrimEnd()],
        };
    }

    // ---- running ----

    private static CommandHandler Handler(NativeCommand c) => ctx =>
    {
        var id = Interlocked.Increment(ref _nextRun);
        var run = new Run(id, ctx, c, Now() + (long)(RunTimeout.TotalSeconds * Stopwatch.Frequency));
        var source = ctx.Source;
        var entity = source.IsPlayer ? source.Player.Value : 0;
        ulong account = 0;
        if (entity != 0 && !source.Player.IsNone && Chat.Available)
        {
            try { account = Chat.FindPlayer(source.Player)?.Account ?? 0; }
            catch (InvalidOperationException) { }
        }
        var request = new NativeCommandRun(id, c, source.Kind, entity, account, source.IsAdmin, ctx.Rest(0));
        lock (Lock) Runs[id] = run;
        var rc = Dispatch(request);
        if (rc != 0)
        {
            lock (Lock) Runs.Remove(id);
            ctx.Fail(rc switch
            {
                NotFound => $"{Commands.Prefix}{c.Name} is not available any more",
                Unavailable or WrongThread => $"{Commands.Prefix}{c.Name} can not run now: no world is running here",
                Revoked => $"{Commands.Prefix}{c.Name} is not available: {Commands.NativeOwnerName(c.OwnerId)} is gone",
                _ => $"{Commands.Prefix}{c.Name} failed (see the server log)",
            });
        }
        ctx.Observe(run.Done.Task);
    };

    private static int Dispatch(NativeCommandRun r)
    {
        if (DispatchOverride is { } over) return over(r);
        var t = T;
        if (t == null || t->Dispatch == null) return Unavailable;
        var name = Encoding.UTF8.GetBytes(r.Command.Name);
        var args = Encoding.UTF8.GetBytes(r.Args);
        fixed (byte* pn = name)
        fixed (byte* pa = args)
        {
            var req = new Request
            {
                Size = (uint)sizeof(Request), Source = (uint)r.Source, Entity = r.Entity, Admin = r.Admin ? 1u : 0u, Account = r.Account,
                Name = new Str { Ptr = pn, Len = (nuint)name.Length }, Args = new Str { Ptr = pa, Len = (nuint)args.Length },
            };
            return t->Dispatch(r.Command.Owner, new Str { Ptr = pn, Len = (nuint)name.Length }, &req, &OnReply, (void*)(nuint)r.Id);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnReply(Reply* reply, void* user)
    {
        // No managed exception crosses the C ABI.
        try
        {
            if (reply == null || reply->Size < (uint)sizeof(Reply)) return;
            Answer((ulong)(nuint)user, reply->Kind, Text(reply->Text));
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: a native command's reply threw: {e.Message}");
        }
    }

    /// <summary>A line or the end of a run (the owner's reply). Off the tick thread it waits for the next tick. A run that
    /// has ended, timed out or never was takes no more.</summary>
    internal static void Answer(ulong id, uint kind, string text)
    {
        var received = Now();
        var onTick = Game.IsTickThread;
        lock (Lock)
        {
            if (!Runs.TryGetValue(id, out var run)) return;
            // A final answer on the tick thread must not overtake a line already waiting for that tick.
            if (!onTick || run.Queued != 0)
            {
                run.Queued++;
                Posted.Enqueue(() => Deliver(id, kind, text, received, queued: true));
                return;
            }
        }
        Deliver(id, kind, text, received, queued: false);
    }

    private static void Deliver(ulong id, uint kind, string text, long received, bool queued)
    {
        Run? run;
        lock (Lock)
        {
            if (!Runs.TryGetValue(id, out run)) return;
            if (queued) run.Queued--;
            if (kind != ReplyLine || received >= run.Deadline) Runs.Remove(id);
        }
        // Check when the reply arrived. A paused world may delay both Drain and Expire.
        if (received >= run.Deadline) { TimeOut(run); return; }
        var name = run.Command.Name;
        switch (kind)
        {
            case ReplyLine:
                try { run.Context.Reply(text); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Backend.Current.Log(0, LogLevel.Warn, $"kiln.chat: a reply of {Commands.Prefix}{name} was lost: {e.Message}");
                }
                break;
            case ReplyDone:
                run.Done.TrySetResult();
                break;
            case ReplyRefused:
            case ReplyFailed:
                var why = text.Length > 0 ? text : $"{Commands.Prefix}{name} was {(kind == ReplyRefused ? "refused" : "not run")}";
                Backend.Current.Log(0, LogLevel.Info, $"kiln.chat: {Commands.Prefix}{name} of {run.Command.OwnerId} {(kind == ReplyRefused ? "refused" : "failed")}: {why}");
                run.Done.TrySetException(new CommandException(why));
                break;
            default:
                run.Done.TrySetException(new CommandException($"{Commands.Prefix}{name} returned an unknown reply kind ({kind})"));
                break;
        }
    }

    private static void Drain()
    {
        while (true)
        {
            Action? work;
            lock (Lock) work = Posted.Count > 0 ? Posted.Dequeue() : null;
            if (work is null) return;
            try { work(); }
            catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: a native command's reply failed: {e.Message}"); }
        }
    }

    private static void Expire()
    {
        List<Run>? late = null;
        lock (Lock)
        {
            if (Runs.Count == 0) return;  // every step: no list when nothing runs
            var now = Now();
            foreach (var r in Runs.Values)
                if (now >= r.Deadline) (late ??= []).Add(r);
            if (late is null) return;
            foreach (var r in late) Runs.Remove(r.Id);
        }
        foreach (var r in late) TimeOut(r);
    }

    private static void TimeOut(Run r)
    {
        Backend.Current.Log(0, LogLevel.Warn, $"kiln.chat: {Commands.Prefix}{r.Command.Name} of {r.Command.OwnerId} did not answer in {RunTimeout.TotalSeconds:0} s");
        r.Done.TrySetException(new CommandException($"{Commands.Prefix}{r.Command.Name} did not answer in time"));
    }

    // The world is going: every run still open ends with the reason (the owner may also answer; the later answer is dropped).
    private static void EndRuns(string why)
    {
        List<Run> open;
        lock (Lock)
        {
            open = [.. Runs.Values];
            Runs.Clear();
            Posted.Clear();
        }
        foreach (var r in open) r.Done.TrySetException(new CommandException(why));
    }
}
