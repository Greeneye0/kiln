// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    [Flags]
    internal enum GameModes : byte
    {
        None = 0,
        After = 1 << 0,
        Before = 1 << 1,
        Call = 1 << 2,
        Cancel = 1 << 3,
        Edit = 1 << 4,
        Observe = 1 << 5,
        Override = 1 << 6,
    }

    internal enum GamePhase : byte
    {
        None = 0,
        Before = 1,
        Override = 2,
        After = 3,
        Observe = 4,
    }

    internal sealed class NativeGameLink(Member target, ulong handle, ulong owner, GamePhase phase,
        int priority, bool boundary, long serial, ulong nativeSeq, string ownerName, string label)
    {
        internal readonly Member Target = target;
        internal readonly ulong Handle = handle;
        internal readonly ulong Owner = owner;
        internal readonly GamePhase Phase = phase;
        internal readonly int Priority = priority;
        internal readonly bool Boundary = boundary;
        internal readonly long Serial = serial;
        internal readonly ulong NativeSeq = nativeSeq;
        internal readonly string OwnerName = ownerName;
        internal readonly string Label = label;
        internal bool Removed;
        internal bool Faulted;
        internal long Calls;
    }

    internal readonly record struct GamePlanItem(Link? Typed, NativeGameLink? Native)
    {
        internal bool IsNative => Native is not null;
        internal int Priority => Native is not null ? Native.Priority : Typed!.Order.Priority;
        internal bool Boundary => Native is not null && Native.Boundary;
        internal long Serial => Native is not null ? Native.Serial : Typed!.Serial;
        internal GamePhase Phase => Native is not null ? Native.Phase : Typed!.Phase;
        internal string OwnerDisplay => Native is not null ? Native.OwnerName : "mod:" + Typed!.User.Id;
        internal string Label => Native is not null ? Native.Label : Typed!.Target.Declaration.Id;
    }

    internal readonly record struct GameSnapshot(
        GamePlanItem[] Before,
        GamePlanItem[] Overrides,
        GamePlanItem[] After,
        GamePlanItem[] Observe);

    internal static int CompareBeforeOrObserve(GamePlanItem a, GamePlanItem b)
    {
        var cmp = b.Priority.CompareTo(a.Priority);
        if (cmp != 0) return cmp;
        cmp = a.Boundary.CompareTo(b.Boundary);
        if (cmp != 0) return cmp;
        return a.Serial.CompareTo(b.Serial);
    }

    internal static int CompareOverride(GamePlanItem a, GamePlanItem b) => a.Serial.CompareTo(b.Serial);

    internal static int CompareAfter(GamePlanItem a, GamePlanItem b) => CompareBeforeOrObserve(b, a);

    internal static GameModes ParseGameModes(JsonElement definition, out string[] modeNames)
    {
        if (!definition.TryGetProperty("modes", out var array) || array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() is < 1 or > 7)
            throw new InvalidDataException("ContractMismatch: invalid gameFunction modes.");

        var mask = GameModes.None;
        var names = new List<string>(array.GetArrayLength());
        string? prior = null;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name ||
                string.CompareOrdinal(prior, name) >= 0)
                throw new InvalidDataException("ContractMismatch: invalid, repeated or unordered gameFunction modes.");
            var bit = name switch
            {
                "after" => GameModes.After,
                "before" => GameModes.Before,
                "call" => GameModes.Call,
                "cancel" => GameModes.Cancel,
                "edit" => GameModes.Edit,
                "observe" => GameModes.Observe,
                "override" => GameModes.Override,
                _ => GameModes.None,
            };
            if (bit == GameModes.None || (mask & bit) != 0)
                throw new InvalidDataException($"ContractMismatch: unsupported gameFunction mode '{name}'.");
            mask |= bit;
            names.Add(name);
            prior = name;
        }
        if ((mask & (GameModes.Cancel | GameModes.Edit)) != 0 && (mask & GameModes.Before) == 0)
            throw new InvalidDataException("ContractMismatch: cancel and edit require before mode.");
        modeNames = names.ToArray();
        return mask;
    }

    internal static uint ToNativeModes(GameModes modes)
    {
        var mask = 0u;
        if ((modes & GameModes.Call) != 0) mask |= NativeLibraryGameRegistry.ModeCall;
        if ((modes & GameModes.Observe) != 0) mask |= NativeLibraryGameRegistry.ModeObserve;
        if ((modes & GameModes.Before) != 0) mask |= NativeLibraryGameRegistry.ModeBefore;
        if ((modes & GameModes.After) != 0) mask |= NativeLibraryGameRegistry.ModeAfter;
        if ((modes & GameModes.Cancel) != 0) mask |= NativeLibraryGameRegistry.ModeCancel;
        if ((modes & GameModes.Override) != 0) mask |= NativeLibraryGameRegistry.ModeOverride;
        return mask;
    }

    internal static uint ToNativePhase(GamePhase phase) => phase switch
    {
        GamePhase.Observe => NativeLibraryGameRegistry.PhaseObserve,
        GamePhase.Before => NativeLibraryGameRegistry.PhaseBefore,
        GamePhase.After => NativeLibraryGameRegistry.PhaseAfter,
        GamePhase.Override => NativeLibraryGameRegistry.PhaseOverride,
        _ => 0u,
    };

    private static bool TryFromNativePhase(uint nativePhase, out GamePhase phase, out GameModes required)
    {
        switch (nativePhase)
        {
            case NativeLibraryGameRegistry.PhaseObserve:
                phase = GamePhase.Observe; required = GameModes.Observe; return true;
            case NativeLibraryGameRegistry.PhaseBefore:
                phase = GamePhase.Before; required = GameModes.Before; return true;
            case NativeLibraryGameRegistry.PhaseAfter:
                phase = GamePhase.After; required = GameModes.After; return true;
            case NativeLibraryGameRegistry.PhaseOverride:
                phase = GamePhase.Override; required = GameModes.Override; return true;
            default:
                phase = GamePhase.None; required = GameModes.None; return false;
        }
    }

    private static bool ResolveGamePhase<T, R>(Delegate handler, out GamePhase phase, out GameModes required, out string name)
    {
        switch (handler)
        {
            case Func<T, LibraryGameChange<T, R>>:
                phase = GamePhase.Before; required = GameModes.Before; name = "before"; return true;
            case Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>:
                phase = GamePhase.Override; required = GameModes.Override; name = "override"; return true;
            case LibraryGameAfter<T, R>:
                phase = GamePhase.After; required = GameModes.After; name = "after"; return true;
            case LibraryGameObserve<T, R>:
                phase = GamePhase.Observe; required = GameModes.Observe; name = "observe"; return true;
            default:
                phase = GamePhase.None; required = GameModes.None; name = ""; return false;
        }
    }

    // Only the internal hook adapter classes in the host-context Kiln.Hooks assembly may use DeclareGameAdapter.
    // Ordinary mod delegates and caller-supplied delegates from any other assembly or ALC are rejected.
    internal static bool TrustedGameAdapter(Delegate handler)
    {
        if (handler.GetInvocationList().Length != 1 || handler.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
            return false;
        var method = handler.Method;
        if (!method.IsPrivate || !string.Equals(method.Name, "InvokeOriginal", StringComparison.Ordinal))
            return false;
        var assembly = method.Module.Assembly;
        if (assembly.IsCollectible || assembly.IsDynamic ||
            !string.Equals(assembly.GetName().Name, "Kiln.Hooks", StringComparison.Ordinal) ||
            AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.GetLoadContext(typeof(LibraryRuntime).Assembly))
            return false;
        if (handler.Target is not ILibraryGameAdapterState || method.DeclaringType is not { Namespace: "Kiln", IsGenericType: true } declaring ||
            !ReferenceEquals(declaring.Assembly, assembly) || !ReferenceEquals(handler.Target.GetType(), declaring))
            return false;
        var genericName = declaring.GetGenericTypeDefinition().Name;
        return genericName is "LibraryGameAdapter`2" or "LibraryGameBridge`2";
    }

    private void PublishCatalog(List<Participant> toAttach)
    {
        foreach (var owner in toAttach)
        {
            LibraryGameCatalog.Attach(owner.Mod.ModContext, owner.SnapshotGameFunctions);
            bool detach;
            lock (_gate)
            {
                detach = owner.Closing;
                if (detach) owner.CatalogAttached = false;
            }
            if (detach) LibraryGameCatalog.Detach(owner.Mod.ModContext);
        }
    }

    private static void DetachCatalog(ModContext context) => LibraryGameCatalog.Detach(context);

    // ---- Native unified registry synchronization & callbacks ----

    private static DynamicPublishSpec BuildPublishSpecLocked(Member member)
    {
        var side = member.Role == LibraryRole.Authority
            ? NativeLibraryGameRegistry.SideServer
            : NativeLibraryGameRegistry.SideClient;
        var thread = member.Role == LibraryRole.Authority
            ? NativeLibraryGameRegistry.ThreadServerTick
            : NativeLibraryGameRegistry.ThreadClientMain;
        var flags = member.NativeCallable ? NativeLibraryGameRegistry.FlagNativeCallable : 0u;
        var adapterOk = member.AdapterStatus == LibraryStatus.Success;
        var initialState = member.Faulted ? NativeLibraryGameRegistry.StateFaulted
            : !adapterOk ? NativeLibraryGameRegistry.StateUnavailable
            : NativeLibraryGameRegistry.StateResolved;
        var version = member.Declaration.Version?.ToString() ?? member.Provider.Mod.Manifest.Version;
        var displayName = DisplayNames.FromKilnName(member.Declaration.Id);
        return new DynamicPublishSpec(
            side,
            thread,
            ToNativeModes(member.Modes),
            initialState,
            flags,
            (uint)member.NativeArgCount,
            (uint)member.NativeStackArgCount,
            member.Provider.Mod.Owner,
            member.Declaration.Id,
            member.Provider.Id,
            displayName,
            version,
            member.DynamicTarget!);
    }

    private DynamicSyncSpec BuildSyncSpecLocked(Member member)
    {
        var available = member.Provider.Ready && !member.NativeFrozen && !member.NativeRetired &&
            member.AdapterStatus == LibraryStatus.Success;
        var subs = new List<(long Serial, DynamicSubRow Row)>(member.Links.Count + member.NativeLinks.Count);
        foreach (var link in member.Links)
        {
            if (link.Removed || link.Handler is null || !link.User.Ready) continue;
            subs.Add((link.Serial, new DynamicSubRow(ToNativePhase(link.Phase), link.Order.Priority,
                "mod:" + link.User.Id, member.Declaration.Id)));
        }
        foreach (var nat in member.NativeLinks)
        {
            if (nat.Removed || nat.Faulted) continue;
            subs.Add((nat.Serial, new DynamicSubRow(ToNativePhase(nat.Phase), nat.Priority, nat.OwnerName, nat.Label)));
        }
        if (subs.Count > 1) subs.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));
        var subRows = subs.Count == 0 ? [] : new DynamicSubRow[subs.Count];
        for (var i = 0; i < subs.Count; i++) subRows[i] = subs[i].Row;

        var ovList = new List<DynamicSubRow>(member.GameOverrides.Length);
        foreach (var item in member.GameOverrides)
        {
            if (item.Native is { } nat)
            {
                if (nat.Removed || nat.Faulted) continue;
                ovList.Add(new DynamicSubRow(NativeLibraryGameRegistry.PhaseOverride, nat.Priority, nat.OwnerName, nat.Label));
            }
            else if (item.Typed is { } typed)
            {
                if (typed.Removed || typed.Handler is null || !typed.User.Ready) continue;
                ovList.Add(new DynamicSubRow(NativeLibraryGameRegistry.PhaseOverride, typed.Order.Priority,
                    "mod:" + typed.User.Id, member.Declaration.Id));
            }
        }
        var ovRows = ovList.Count == 0 ? [] : ovList.ToArray();

        var state = member.Faulted ? NativeLibraryGameRegistry.StateFaulted
            : !available ? NativeLibraryGameRegistry.StateUnavailable
            : subRows.Length > 0 ? NativeLibraryGameRegistry.StateHooked
            : NativeLibraryGameRegistry.StateResolved;
        return new DynamicSyncSpec(state, (uint)subRows.Length, (uint)ovRows.Length, subRows, ovRows);
    }

    internal void SyncDynamicMember(Member member)
    {
        if (_gameRegistry is not { } reg || !member.GameFunction) return;
        uint sid;
        ulong gen;
        DynamicSyncSpec spec;
        lock (_gate)
        {
            if (member.NativeGeneration == 0 || member.NativeRetired) return;
            sid = member.NativeStableId;
            gen = member.NativeGeneration;
            spec = BuildSyncSpecLocked(member);
        }
        reg.Sync(sid, gen, in spec);
    }

    internal void OnAdapterStateChanged(Member member)
    {
        if (_gameRegistry is not { } reg || !member.GameFunction) return;
        uint sid;
        ulong gen;
        bool freeze = false;
        DynamicSyncSpec spec = default;
        lock (_gate)
        {
            if (member.NativeGeneration == 0 || member.NativeRetired) return;
            sid = member.NativeStableId;
            gen = member.NativeGeneration;
            var status = member.AdapterStatus;
            if (status is LibraryStatus.Unavailable or LibraryStatus.StaleGeneration)
            {
                member.NativeFrozen = true;
                freeze = true;
            }
            else
            {
                spec = BuildSyncSpecLocked(member);
            }
            Changed();
        }
        if (freeze) reg.Freeze(sid, gen, NativeLibraryGameRegistry.StateUnavailable);
        else reg.Sync(sid, gen, in spec);
    }

    internal void NotifyModDisabled(LoadedMod mod)
    {
        if (_gameRegistry is not { } reg || mod.Library is not { } owner) return;
        List<(uint Sid, ulong Gen)>? toFreeze = null;
        lock (_gate)
        {
            foreach (var member in owner.Members.Values)
            {
                if (!member.GameFunction || member.NativeGeneration == 0 || member.NativeRetired) continue;
                member.NativeFrozen = true;
                (toFreeze ??= []).Add((member.NativeStableId, member.NativeGeneration));
            }
            if (toFreeze is not null) Changed();
        }
        if (toFreeze is not null)
        {
            foreach (var (sid, gen) in toFreeze)
                reg.Freeze(sid, gen, NativeLibraryGameRegistry.StateUnavailable);
        }
    }

    internal int HandleNativeSubscribe(Member member, ulong generation, ulong subHandle, ulong subOwner, uint phase,
        int priority, uint boundary, ulong seq, string ownerName, string label)
    {
        if (!TryFromNativePhase(phase, out var gamePhase, out var required))
            return NativeLibraryGameRegistry.InvalidArgument;
        uint sid;
        DynamicSyncSpec sync;
        lock (_gate)
        {
            if (member.NativeGeneration != generation || member.NativeFrozen || member.NativeRetired ||
                !member.Provider.Ready || member.Faulted || member.AdapterStatus != LibraryStatus.Success)
                return NativeLibraryGameRegistry.Unavailable;
            if (!member.HasMode(required))
                return NativeLibraryGameRegistry.ErrModeDenied;
            var link = new NativeGameLink(member, subHandle, subOwner, gamePhase, priority, boundary != 0,
                ++_serial, seq, ownerName, label);
            member.NativeLinks.Add(link);
            member.Reorder();
            sid = member.NativeStableId;
            sync = BuildSyncSpecLocked(member);
        }
        _gameRegistry?.Sync(sid, generation, in sync);
        return NativeLibraryGameRegistry.Ok;
    }

    internal void HandleNativeUnsubscribe(Member member, ulong generation, ulong subHandle)
    {
        uint sid = 0;
        bool shouldSync = false;
        DynamicSyncSpec sync = default;
        lock (_gate)
        {
            if (member.NativeGeneration != generation) return;
            for (var i = 0; i < member.NativeLinks.Count; i++)
            {
                var nat = member.NativeLinks[i];
                if (nat.Handle != subHandle) continue;
                nat.Removed = true;
                member.NativeLinks.RemoveAt(i);
                member.Reorder();
                if (!member.NativeRetired)
                {
                    sid = member.NativeStableId;
                    sync = BuildSyncSpecLocked(member);
                    shouldSync = true;
                }
                break;
            }
        }
        if (shouldSync) _gameRegistry?.Sync(sid, generation, in sync);
    }

    internal void HandleNativeReleased(Member member)
    {
        Interlocked.Decrement(ref member.Provider.Outstanding);
    }

    internal unsafe int InvokeFromNative<T, R>(Member<T, R> member, ulong callerOwner, uint stableId,
        ulong generation, KilnNativeCallFrame* frame)
    {
        if (frame == null) return NativeLibraryGameRegistry.InvalidArgument;
        if (member.FrameCodec is not { } codec) return NativeLibraryGameRegistry.ErrIncompatibleSignature;
        if (LibraryExecution.InObservation || TaskExecutionScope.Current is not null || TaskExecutionScope.InMenuHop)
            return NativeLibraryGameRegistry.WrongThread;
        if (!codec.TryReadRequest(frame, out var input))
            return NativeLibraryGameRegistry.InvalidArgument;

        Func<T, LibraryAnswer<R>>? implementation;
        GameSnapshot gameSnapshot;
        long worldEpoch;
        bool callerChanged;
        var provider = member.Provider;
        var callerLabel = callerOwner == 0 ? "native:kiln" : "native:" + callerOwner;

        lock (_gate)
        {
            if (member.NativeStableId != stableId || member.NativeGeneration != generation ||
                member.NativeFrozen || member.NativeRetired)
                return NativeLibraryGameRegistry.Unavailable;
            if (!member.HasMode(GameModes.Call))
                return NativeLibraryGameRegistry.ErrModeDenied;
            if (member.Faulted)
                return NativeLibraryGameRegistry.ErrFaulted;
            if (!provider.Ready || member.AdapterStatus != LibraryStatus.Success)
                return NativeLibraryGameRegistry.Unavailable;
            if (!member.Query && (t_frame.ReadOnly || LibraryExecution.ReadOnly))
                return NativeLibraryGameRegistry.ErrModeDenied;

            var world = WorldFor(member.Role);
            if (world.Id is null || world.Thread == 0)
                return NativeLibraryGameRegistry.Unavailable;
            if (world.Thread != Environment.CurrentManagedThreadId)
                return NativeLibraryGameRegistry.WrongThread;
            if (t_frame.Depth >= DepthLimit)
            {
                member.Refusals++;
                member.LastCaller = callerLabel;
                member.LastStatus = LibraryStatus.DepthExceeded;
                member.LastCallRefusal = CaptureRefusal(member, callerLabel, LibraryStatus.DepthExceeded);
                Changed();
                return NativeLibraryGameRegistry.InvalidArgument;
            }
            if (t_count != 0)
            {
                if (t_frame.Setup || t_frame.Owner.Runtime != this)
                    return NativeLibraryGameRegistry.ErrModeDenied;
                if (t_frame.Role != member.Role)
                    return NativeLibraryGameRegistry.ErrWrongSide;
                if (t_frame.Inputs is { Current: false })
                    return NativeLibraryGameRegistry.Unavailable;
                if (t_frame.Epoch != world.Epoch || !t_frame.Owner.Ready || t_frame.Path is { Current: false })
                    return NativeLibraryGameRegistry.Unavailable;
                var pathStatus = CheckCallPath(member);
                if (pathStatus != LibraryStatus.Success)
                {
                    var changed = pathStatus == LibraryStatus.Reentrant || member.LastStatus != pathStatus ||
                        member.LastCaller != callerLabel || member.Refusals == 0;
                    member.Refusals++;
                    member.LastCaller = callerLabel;
                    member.LastStatus = pathStatus;
                    if (pathStatus == LibraryStatus.Reentrant)
                        member.LastCallRefusal = CaptureRefusal(member, callerLabel, pathStatus);
                    if (changed) Changed();
                    else Counted();
                    return pathStatus == LibraryStatus.Reentrant
                        ? NativeLibraryGameRegistry.InvalidArgument
                        : NativeLibraryGameRegistry.Unavailable;
                }
            }
            else if (GameSession is { } session && !session(member.Role, world.Token))
            {
                return NativeLibraryGameRegistry.Unavailable;
            }

            if (!member.ValidInput(input))
            {
                var changed = member.LastStatus != LibraryStatus.InvalidRequest ||
                    member.LastCaller != callerLabel || member.Refusals == 0;
                member.Refusals++;
                member.LastCaller = callerLabel;
                member.LastStatus = LibraryStatus.InvalidRequest;
                if (changed) Changed();
                else Counted();
                return NativeLibraryGameRegistry.InvalidArgument;
            }

            implementation = member.Call;
            if (implementation is null) return NativeLibraryGameRegistry.Unavailable;
            gameSnapshot = new(member.GameBefore, member.GameOverrides, member.GameAfter, member.GameObserve);
            worldEpoch = world.Epoch;
            callerChanged = member.LastCaller != callerLabel;
            member.Calls++;
            member.LastCaller = callerLabel;
            member.Inside++;
            provider.Inside++;
        }

        var start = Stopwatch.GetTimestamp();
        var work = new MemberWork<T, R>(
            right: null,
            member: member,
            input: input,
            initial: default!,
            inputs: t_frame.Inputs,
            implementation: implementation,
            numberCall: null,
            snapshot: [],
            gameSnapshot: gameSnapshot,
            explicitCaller: null,
            explicitOrigin: t_count == 0 ? callerLabel : t_frame.Origin,
            explicitRole: member.Role,
            explicitEpoch: worldEpoch);
        try
        {
            OwnedWork<MemberWork<T, R>>.Invoke(provider, ref work);
        }
        finally
        {
            lock (_gate)
            {
                if (work.Admitted is { } last) last.Inside--;
                ref var answer = ref work.Answer;
                if (answer.Outcome == LibraryOutcome.Completed && WorldFor(member.Role).Epoch != worldEpoch)
                    answer = new(LibraryStatus.StaleGeneration, interrupted: work.Entered);
                var changed = callerChanged || member.LastStatus != answer.Status ||
                    member.LastCaller != callerLabel || member.Calls == 1;
                member.LastCaller = callerLabel;
                member.LastStatus = answer.Status;
                member.Elapsed += Stopwatch.GetTimestamp() - start;
                if (changed) Changed();
                else Counted();
                member.Inside--;
                provider.Inside--;
            }
        }

        if (work.Answer.Succeeded)
            return codec.TryWriteReturn(frame, work.Answer.Value)
                ? NativeLibraryGameRegistry.Ok
                : NativeLibraryGameRegistry.ErrFaulted;

        return work.Answer.Status switch
        {
            LibraryStatus.ProviderFault or LibraryStatus.InvalidResponse => NativeLibraryGameRegistry.ErrFaulted,
            LibraryStatus.WrongThread => NativeLibraryGameRegistry.WrongThread,
            LibraryStatus.WrongRole => NativeLibraryGameRegistry.ErrWrongSide,
            LibraryStatus.UnauthorizedOrigin or LibraryStatus.EffectViolation => NativeLibraryGameRegistry.ErrModeDenied,
            LibraryStatus.InvalidRequest or LibraryStatus.Reentrant or LibraryStatus.DepthExceeded => NativeLibraryGameRegistry.InvalidArgument,
            _ => NativeLibraryGameRegistry.Unavailable,
        };
    }

    private void DisableGameLink(Link link, Member member, LibraryStatus status)
    {
        bool syncNative;
        lock (_gate)
        {
            link.Disable(status);
            CancelCaptures(link);
            Changed();
            syncNative = member.GameFunction && member.NativeGeneration != 0 && !member.NativeRetired;
        }
        if (syncNative) SyncDynamicMember(member);
        ReportManagedFault(link.User.Mod, member.Declaration.Id, status);
    }

    private LibraryStatus CheckGameStepLocked(Member member, ref Participant? admitted)
    {
        if (admitted is not null)
        {
            admitted.Inside--;
            admitted = null;
        }
        if (t_frame.Inputs is { Current: false }) return LibraryStatus.Unavailable;
        if (!member.Provider.Ready || WorldFor(member.Role).Epoch != t_frame.Epoch ||
            t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
            return LibraryStatus.StaleGeneration;
        if (member.Faulted) return LibraryStatus.Unavailable;
        return member.AdapterStatus;
    }

    private unsafe LibraryResult<R> RunGameFunction<T, R>(Invocation<T, R>? right, Member<T, R> member,
        Func<T, LibraryAnswer<R>> implementation, GameSnapshot snapshot, T input,
        ref bool entered, ref Participant? admitted)
    {
        var current = input;
        var cancelled = false;
        var hasReply = false;
        var overridden = false;
        var origCalled = false;
        R finalReply = default!;
        var cancellerIndex = -1;
        ulong ranBeforeMask = 0;
        bool[]? ranBeforeExt = null;
        var sharedStackBuf = stackalloc ulong[LibraryGameFrameCodec<T, R>.MaxArgs];
        var sharedSavedArgs = stackalloc ulong[LibraryGameFrameCodec<T, R>.MaxArgs];

        // 1. Before hooks (unified typed + native: Priority DESC, Boundary ASC, Serial ASC)
        for (var bi = 0; bi < snapshot.Before.Length; bi++)
        {
            var item = snapshot.Before[bi];
            if (item.Native is { } nat)
            {
                if (_gameRegistry is not { } reg || member.FrameCodec is not { } codec) continue;
                uint sid;
                ulong gen;
                lock (_gate)
                {
                    var step = CheckGameStepLocked(member, ref admitted);
                    if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                    if (nat.Removed || nat.Faulted || member.NativeGeneration == 0 || member.NativeRetired) continue;
                    sid = member.NativeStableId;
                    gen = member.NativeGeneration;
                    nat.Calls++;
                    entered = true;
                }

                KilnNativeCallFrame nframe = default;
                if (codec.StackArgCount > 0)
                {
                    new Span<ulong>(sharedStackBuf, LibraryGameFrameCodec<T, R>.MaxArgs).Clear();
                    nframe.Stack = sharedStackBuf;
                }
                if (!codec.TryWriteRequest(&nframe, current)) continue;
                codec.SnapshotArgSlots(&nframe, sharedSavedArgs);

                var ncall = new KilnNativeGameFuncCall
                {
                    Size = (uint)sizeof(KilnNativeGameFuncCall),
                    Flags = 0,
                    FuncId = sid,
                    Frame = &nframe,
                    Handle = nat.Handle,
                };
                var inv = reg.InvokeSub(sid, gen, nat.Handle, &ncall, null, null);
                if (inv.ReturnCode != NativeLibraryGameRegistry.Ok || inv.Faulted)
                    continue;

                if (bi < 64) ranBeforeMask |= 1UL << bi;
                else (ranBeforeExt ??= new bool[snapshot.Before.Length])[bi] = true;

                var invalid = false;
                if (codec.ArgSlotsChanged(&nframe, sharedSavedArgs))
                {
                    if (member.HasMode(GameModes.Edit) && codec.TryReadRequest(&nframe, out var edited) &&
                        member.ValidInput(edited))
                        current = edited;
                    else
                        invalid = true;
                }
                if (!invalid && (ncall.Flags & NativeLibraryGameRegistry.CallCancelled) != 0)
                {
                    if (member.HasMode(GameModes.Cancel) && codec.TryReadReturn(&nframe, out var cancelReply) &&
                        member.ValidValue!(cancelReply))
                    {
                        cancelled = true;
                        cancellerIndex = bi;
                        finalReply = cancelReply;
                        hasReply = true;
                    }
                    else
                    {
                        invalid = true;
                    }
                }
                if (invalid)
                {
                    reg.DisableSub(sid, gen, nat.Handle, NativeLibraryGameRegistry.PhaseBefore);
                    continue;
                }
                if (cancelled) break;
                continue;
            }

            var link = item.Typed!;
            Func<T, LibraryGameChange<T, R>>? handler;
            lock (_gate)
            {
                var step = CheckGameStepLocked(member, ref admitted);
                if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                if (link.Removed || !link.User.Ready || link.Handler is not Func<T, LibraryGameChange<T, R>> typed)
                    continue;
                handler = typed;
                link.Calls++;
                Counted();
                admitted = link.User;
                admitted.Inside++;
                entered = true;
            }

            var visit = new BeforeWork<T, R>(member, link, handler, current);
            OwnedWork<BeforeWork<T, R>>.Invoke(link.User, ref visit);

            if (visit.Threw)
            {
                DisableGameLink(link, member, LibraryStatus.ProviderFault);
                continue;
            }

            if (bi < 64) ranBeforeMask |= 1UL << bi;
            else (ranBeforeExt ??= new bool[snapshot.Before.Length])[bi] = true;

            switch (visit.Change.Verdict)
            {
                case LibraryGameVerdict.Pass:
                    break;
                case LibraryGameVerdict.Edit:
                    if (member.HasMode(GameModes.Edit) && member.ValidInput(visit.Change.Request))
                        current = visit.Change.Request;
                    else
                        DisableGameLink(link, member, LibraryStatus.InvalidResponse);
                    break;
                case LibraryGameVerdict.Cancel:
                    if (member.HasMode(GameModes.Cancel) && member.ValidValue!(visit.Change.Reply))
                    {
                        cancelled = true;
                        cancellerIndex = bi;
                        finalReply = visit.Change.Reply;
                        hasReply = true;
                    }
                    else
                        DisableGameLink(link, member, LibraryStatus.InvalidResponse);
                    break;
                default:
                    DisableGameLink(link, member, LibraryStatus.InvalidResponse);
                    break;
            }

            if (cancelled) break;
        }

        // 2. Winning override (latest eligible in shared Serial order across typed and native) or direct original
        if (!cancelled)
        {
            Link? typedWinner = null;
            Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>>? typedWinnerHandler = null;
            NativeGameLink? nativeWinner = null;
            uint nativeSid = 0;
            ulong nativeGen = 0;

            lock (_gate)
            {
                var step = CheckGameStepLocked(member, ref admitted);
                if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                for (var i = snapshot.Overrides.Length - 1; i >= 0; --i)
                {
                    var candidate = snapshot.Overrides[i];
                    if (candidate.Native is { } nat)
                    {
                        if (nat.Removed || nat.Faulted || _gameRegistry is null || member.FrameCodec is null ||
                            member.NativeGeneration == 0 || member.NativeRetired)
                            continue;
                        nativeWinner = nat;
                        nativeSid = member.NativeStableId;
                        nativeGen = member.NativeGeneration;
                        nat.Calls++;
                        entered = true;
                        break;
                    }
                    var link = candidate.Typed!;
                    if (link.Removed || !link.User.Ready ||
                        link.Handler is not Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>> typed)
                        continue;
                    typedWinner = link;
                    typedWinnerHandler = typed;
                    link.Calls++;
                    Counted();
                    admitted = link.User;
                    admitted.Inside++;
                    entered = true;
                    break;
                }
            }

            if (nativeWinner is not null)
            {
                overridden = true;
                var reg = _gameRegistry!;
                var codec = member.FrameCodec!;
                KilnNativeCallFrame nframe = default;
                if (codec.StackArgCount > 0)
                {
                    new Span<ulong>(sharedStackBuf, LibraryGameFrameCodec<T, R>.MaxArgs).Clear();
                    nframe.Stack = sharedStackBuf;
                }
                if (!codec.TryWriteRequest(&nframe, current))
                    return new(LibraryStatus.InvalidRequest, interrupted: entered);

                var ncall = new KilnNativeGameFuncCall
                {
                    Size = (uint)sizeof(KilnNativeGameFuncCall),
                    Flags = NativeLibraryGameRegistry.CallOverridden,
                    FuncId = nativeSid,
                    Frame = &nframe,
                    Handle = nativeWinner.Handle,
                };
                var gate = new NativeOriginalGate<T, R>(this, right, member, implementation, codec, Environment.CurrentManagedThreadId);
                var gateHandle = GCHandle.Alloc(gate);
                DynamicInvokeResult inv;
                try
                {
                    inv = reg.InvokeSub(nativeSid, nativeGen, nativeWinner.Handle, &ncall,
                        &TrampolineDynamicOriginal, (void*)GCHandle.ToIntPtr(gateHandle));
                }
                finally
                {
                    gate.Close();
                    gateHandle.Free();
                }
                origCalled = gate.OriginalEntered;

                // Provider failure during call_original outranks any override answer.
                if (gate.OriginalStatus is LibraryStatus.ProviderFault or LibraryStatus.InvalidResponse)
                    return new(gate.OriginalStatus);
                if (gate.OriginalEntered && gate.OriginalStatus == LibraryStatus.Rejected)
                    return new(LibraryStatus.Rejected);
                if (gate.OriginalEntered && gate.OriginalStatus != LibraryStatus.Success)
                    return new(gate.OriginalStatus, interrupted: entered);

                if (inv.ReturnCode == NativeLibraryGameRegistry.Ok && !inv.Faulted)
                {
                    if (codec.TryReadReturn(&nframe, out var ovReply) && member.ValidValue!(ovReply))
                    {
                        finalReply = ovReply;
                        hasReply = true;
                    }
                    else
                    {
                        reg.DisableSub(nativeSid, nativeGen, nativeWinner.Handle, NativeLibraryGameRegistry.PhaseOverride);
                        if (gate.OriginalEntered)
                        {
                            if (gate.OriginalStatus == LibraryStatus.Success) { finalReply = gate.OriginalValue; hasReply = true; }
                            else if (gate.OriginalStatus == LibraryStatus.Rejected) return new(LibraryStatus.Rejected);
                            else return new(gate.OriginalStatus, interrupted: entered);
                        }
                        else
                        {
                            lock (_gate)
                            {
                                var step = CheckGameStepLocked(member, ref admitted);
                                if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                            }
                            var direct = InvokeOriginalDirect(member, implementation, current, ref entered, out finalReply, out hasReply);
                            if (direct is { } failedDirect) return failedDirect;
                            origCalled = true;
                        }
                    }
                }
                else
                {
                    // Native override faulted (already disabled by core) or vanished/revoked before running.
                    if (gate.OriginalEntered)
                    {
                        if (gate.OriginalStatus == LibraryStatus.Success) { finalReply = gate.OriginalValue; hasReply = true; }
                        else if (gate.OriginalStatus == LibraryStatus.Rejected) return new(LibraryStatus.Rejected);
                        else return new(gate.OriginalStatus, interrupted: entered);
                    }
                    else
                    {
                        lock (_gate)
                        {
                            var step = CheckGameStepLocked(member, ref admitted);
                            if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                        }
                        var direct = InvokeOriginalDirect(member, implementation, current, ref entered, out finalReply, out hasReply);
                        if (direct is { } failedDirect) return failedDirect;
                        origCalled = true;
                    }
                }
            }
            else if (typedWinner is not null && typedWinnerHandler is not null)
            {
                overridden = true;
                var gate = new OriginalGate<T, R>(this, right, member, implementation, typedWinner, Environment.CurrentManagedThreadId);
                var handle = new LibraryOriginal<T, R>(gate);
                var visit = new OverrideWork<T, R>(member, typedWinner, typedWinnerHandler, current, handle, gate);
                try
                {
                    OwnedWork<OverrideWork<T, R>>.Invoke(typedWinner.User, ref visit);
                }
                finally
                {
                    gate.Close();
                    GC.KeepAlive(gate);
                }
                origCalled = gate.OriginalEntered;

                // A provider failure during original.Invoke outranks any override answer.
                if (gate.OriginalStatus is LibraryStatus.ProviderFault or LibraryStatus.InvalidResponse)
                {
                    if (visit.Threw) DisableGameLink(typedWinner, member, LibraryStatus.ProviderFault);
                    return new(gate.OriginalStatus);
                }
                if (gate.OriginalEntered && gate.OriginalStatus is not (LibraryStatus.Success or LibraryStatus.Rejected))
                {
                    if (visit.Threw) DisableGameLink(typedWinner, member, LibraryStatus.ProviderFault);
                    return new(gate.OriginalStatus, interrupted: entered);
                }

                if (!visit.Threw && visit.Answer.Status == LibraryStatus.Rejected)
                    return new(LibraryStatus.Rejected);

                if (!visit.Threw && visit.Answer.Status == LibraryStatus.Success && member.ValidValue!(visit.Answer.Value))
                {
                    finalReply = visit.Answer.Value;
                    hasReply = true;
                }
                else
                {
                    // Do not fault an innocent override when original.Invoke returned default because the
                    // world, inputs, provider, call path or this subscription retired during the override.
                    if (!visit.Threw && visit.Answer.Status == LibraryStatus.Unavailable)
                    {
                        LibraryStatus lifecycle;
                        lock (_gate)
                        {
                            if (t_frame.Inputs is { Current: false } || member.Faulted)
                                lifecycle = LibraryStatus.Unavailable;
                            else if (typedWinner.Removed || !typedWinner.User.Ready || !member.Provider.Ready ||
                                WorldFor(member.Role).Epoch != t_frame.Epoch ||
                                t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                                lifecycle = LibraryStatus.StaleGeneration;
                            else
                                lifecycle = LibraryStatus.Success;
                        }
                        if (lifecycle != LibraryStatus.Success)
                            return new(lifecycle, interrupted: entered);
                    }

                    // Override threw or returned an invalid reply: disable this override link once.
                    DisableGameLink(typedWinner, member, visit.Threw ? LibraryStatus.ProviderFault : LibraryStatus.InvalidResponse);
                    if (gate.OriginalEntered)
                    {
                        // Preserve once-only original without re-invoking the provider.
                        if (gate.OriginalStatus == LibraryStatus.Success)
                        {
                            finalReply = gate.OriginalValue;
                            hasReply = true;
                        }
                        else if (gate.OriginalStatus == LibraryStatus.Rejected)
                            return new(LibraryStatus.Rejected);
                        else
                            return new(gate.OriginalStatus, interrupted: entered);
                    }
                    else
                    {
                        // Original has not run yet: fall back once to provider's original.
                        lock (_gate)
                        {
                            var step = CheckGameStepLocked(member, ref admitted);
                            if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                        }
                        var direct = InvokeOriginalDirect(member, implementation, current, ref entered, out finalReply, out hasReply);
                        if (direct is { } failedDirect) return failedDirect;
                        origCalled = true;
                    }
                }
            }
            else
            {
                var direct = InvokeOriginalDirect(member, implementation, current, ref entered, out finalReply, out hasReply);
                if (direct is { } failedDirect) return failedDirect;
                origCalled = true;
            }
        }

        var outcomeFlags = (cancelled ? NativeLibraryGameRegistry.CallCancelled : 0u) |
            (overridden ? NativeLibraryGameRegistry.CallOverridden : 0u) |
            (origCalled ? NativeLibraryGameRegistry.CallOrigCalled : 0u);

        // 3. After hooks (unified typed + native: Priority ASC, Boundary DESC, Serial DESC — reverse of Before).
        // Typed After is skipped on cancel; reached native After runs on cancel with KILN_GF_CALL_CANCELLED.
        if (hasReply)
        {
            foreach (var item in snapshot.After)
            {
                if (item.Native is { } nat)
                {
                    if (_gameRegistry is not { } reg || member.FrameCodec is not { } codec) continue;
                    if (cancelled && !NativeAfterReachedOnCancel(item, snapshot.Before, cancellerIndex, ranBeforeMask, ranBeforeExt))
                        continue;
                    uint sid;
                    ulong gen;
                    lock (_gate)
                    {
                        var step = CheckGameStepLocked(member, ref admitted);
                        if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                        if (nat.Removed || nat.Faulted || member.NativeGeneration == 0 || member.NativeRetired) continue;
                        sid = member.NativeStableId;
                        gen = member.NativeGeneration;
                        nat.Calls++;
                        entered = true;
                    }

                    // Outcome frame is a read-only copy: writes to return registers cannot bypass provider contracts.
                    KilnNativeCallFrame nframe = default;
                    if (codec.StackArgCount > 0)
                    {
                        new Span<ulong>(sharedStackBuf, LibraryGameFrameCodec<T, R>.MaxArgs).Clear();
                        nframe.Stack = sharedStackBuf;
                    }
                    if (!codec.TryWriteRequest(&nframe, current) || !codec.TryWriteReturn(&nframe, finalReply))
                        continue;
                    var ncall = new KilnNativeGameFuncCall
                    {
                        Size = (uint)sizeof(KilnNativeGameFuncCall),
                        Flags = outcomeFlags,
                        FuncId = sid,
                        Frame = &nframe,
                        Handle = nat.Handle,
                    };
                    reg.InvokeSub(sid, gen, nat.Handle, &ncall, null, null);
                    continue;
                }

                if (cancelled) continue;
                var link = item.Typed!;
                LibraryGameAfter<T, R>? handler;
                lock (_gate)
                {
                    var step = CheckGameStepLocked(member, ref admitted);
                    if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                    if (link.Removed || !link.User.Ready || link.Handler is not LibraryGameAfter<T, R> typed)
                        continue;
                    handler = typed;
                    link.Calls++;
                    Counted();
                    admitted = link.User;
                    admitted.Inside++;
                    entered = true;
                }

                var visit = new AfterWork<T, R>(member, link, handler, current, finalReply);
                OwnedWork<AfterWork<T, R>>.Invoke(link.User, ref visit);
                if (visit.Threw) DisableGameLink(link, member, LibraryStatus.ProviderFault);
            }
        }

        // 4. Observe hooks (unified typed + native: Priority DESC, Boundary ASC, Serial ASC; always read-only;
        //    runs on normal, override, and valid cancel)
        if (hasReply)
        {
            foreach (var item in snapshot.Observe)
            {
                if (item.Native is { } nat)
                {
                    if (_gameRegistry is not { } reg || member.FrameCodec is not { } codec) continue;
                    uint sid;
                    ulong gen;
                    lock (_gate)
                    {
                        var step = CheckGameStepLocked(member, ref admitted);
                        if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                        if (nat.Removed || nat.Faulted || member.NativeGeneration == 0 || member.NativeRetired) continue;
                        sid = member.NativeStableId;
                        gen = member.NativeGeneration;
                        nat.Calls++;
                        entered = true;
                    }

                    KilnNativeCallFrame nframe = default;
                    if (codec.StackArgCount > 0)
                    {
                        new Span<ulong>(sharedStackBuf, LibraryGameFrameCodec<T, R>.MaxArgs).Clear();
                        nframe.Stack = sharedStackBuf;
                    }
                    if (!codec.TryWriteRequest(&nframe, current) || !codec.TryWriteReturn(&nframe, finalReply))
                        continue;
                    var ncall = new KilnNativeGameFuncCall
                    {
                        Size = (uint)sizeof(KilnNativeGameFuncCall),
                        Flags = outcomeFlags,
                        FuncId = sid,
                        Frame = &nframe,
                        Handle = nat.Handle,
                    };
                    var prevReadOnly = LibraryExecution.ReadOnly;
                    LibraryExecution.ReadOnly = true;
                    try
                    {
                        reg.InvokeSub(sid, gen, nat.Handle, &ncall, null, null);
                    }
                    finally
                    {
                        LibraryExecution.ReadOnly = prevReadOnly;
                    }
                    continue;
                }

                var link = item.Typed!;
                LibraryGameObserve<T, R>? handler;
                lock (_gate)
                {
                    var step = CheckGameStepLocked(member, ref admitted);
                    if (step != LibraryStatus.Success) return new(step, interrupted: entered);
                    if (link.Removed || !link.User.Ready || link.Handler is not LibraryGameObserve<T, R> typed)
                        continue;
                    handler = typed;
                    link.Calls++;
                    Counted();
                    admitted = link.User;
                    admitted.Inside++;
                    entered = true;
                }

                var visit = new ObserveWork<T, R>(member, link, handler, current, finalReply);
                OwnedWork<ObserveWork<T, R>>.Invoke(link.User, ref visit);
                if (visit.Threw) DisableGameLink(link, member, LibraryStatus.ProviderFault);
            }
        }

        return new(LibraryStatus.Success, finalReply);
    }

    private static bool NativeAfterReachedOnCancel(GamePlanItem afterItem, GamePlanItem[] before, int cancellerIndex,
        ulong ranBeforeMask, bool[]? ranBeforeExt)
    {
        if (cancellerIndex < 0 || cancellerIndex >= before.Length) return false;
        var nat = afterItem.Native!;
        if (nat.Owner != 0)
        {
            var hasActiveBelow = false;
            for (var bi = 0; bi < before.Length; bi++)
            {
                if (before[bi].Native is not { } bn || bn.Owner != nat.Owner) continue;
                var ran = bi < 64 ? (ranBeforeMask & (1UL << bi)) != 0 : (ranBeforeExt is not null && ranBeforeExt[bi]);
                if (ran) return true;
                if (bi > cancellerIndex && !bn.Removed && !bn.Faulted) hasActiveBelow = true;
            }
            if (hasActiveBelow) return false;
        }
        return CompareBeforeOrObserve(afterItem, before[cancellerIndex]) < 0;
    }

    private LibraryResult<R>? InvokeOriginalDirect<T, R>(Member<T, R> member, Func<T, LibraryAnswer<R>> implementation,
        T current, ref bool entered, out R value, out bool hasReply)
    {
        value = default!;
        hasReply = false;
        entered = true;
        LibraryAnswer<R> reply;
        try { reply = implementation(current); }
        catch (Exception)
        {
            Fail(member, LibraryStatus.ProviderFault);
            return new(LibraryStatus.ProviderFault);
        }
        if (reply.Status == LibraryStatus.Rejected) return new(LibraryStatus.Rejected);
        if (reply.Status == LibraryStatus.Success && member.ValidValue!(reply.Value))
        {
            value = reply.Value;
            hasReply = true;
            return null;
        }
        Fail(member, LibraryStatus.InvalidResponse);
        return new(LibraryStatus.InvalidResponse);
    }

    private unsafe interface INativeOriginalGate
    {
        int InvokeNativeOriginal(KilnNativeCallFrame* frame);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int TrampolineDynamicOriginal(void* origCtx, KilnNativeCallFrame* frame)
    {
        try
        {
            if (origCtx == null || frame == null) return NativeLibraryGameRegistry.InvalidArgument;
            var gate = (INativeOriginalGate?)GCHandle.FromIntPtr((nint)origCtx).Target;
            return gate is null ? NativeLibraryGameRegistry.Unavailable : gate.InvokeNativeOriginal(frame);
        }
        catch
        {
            return NativeLibraryGameRegistry.ErrFaulted;
        }
    }

    private sealed unsafe class NativeOriginalGate<T, R>(LibraryRuntime runtime, Invocation<T, R>? right,
        Member<T, R> member, Func<T, LibraryAnswer<R>> implementation,
        LibraryGameFrameCodec<T, R> codec, int threadId) : INativeOriginalGate
    {
        private bool _closed;
        private bool _consumed;

        internal bool OriginalEntered;
        internal LibraryStatus OriginalStatus = LibraryStatus.Unavailable;
        internal R OriginalValue = default!;

        internal void Close() => Volatile.Write(ref _closed, true);

        public int InvokeNativeOriginal(KilnNativeCallFrame* frame)
        {
            if (Volatile.Read(ref _closed) || Environment.CurrentManagedThreadId != threadId || frame == null)
                return NativeLibraryGameRegistry.InvalidArgument;
            if (LibraryExecution.InObservation)
                return NativeLibraryGameRegistry.WrongThread;
            if (_consumed)
                return OriginalStatus == LibraryStatus.Success ? NativeLibraryGameRegistry.Ok : NativeLibraryGameRegistry.Unavailable;
            if (!codec.TryReadRequest(frame, out var request) || !member.ValidInput(request))
                return NativeLibraryGameRegistry.InvalidArgument;

            lock (runtime._gate)
            {
                if (member.Faulted || t_frame.Inputs is { Current: false })
                    return NativeLibraryGameRegistry.Unavailable;
                if (!member.Provider.Ready || member.AdapterStatus != LibraryStatus.Success ||
                    runtime.WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                    return NativeLibraryGameRegistry.Unavailable;
            }

            _consumed = true;
            OriginalEntered = true;
            var work = new OriginalWork<T, R>(right, member, member.Provider, implementation, request);
            OwnedWork<OriginalWork<T, R>>.Invoke(member.Provider, ref work);

            if (work.Faulted)
            {
                OriginalStatus = work.FaultStatus;
                runtime.Fail(member, work.FaultStatus);
                return NativeLibraryGameRegistry.ErrFaulted;
            }

            LibraryStatus postStatus = LibraryStatus.Success;
            lock (runtime._gate)
            {
                if (t_frame.Inputs is { Current: false })
                    postStatus = LibraryStatus.Unavailable;
                else if (runtime.WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    !member.Provider.Ready || t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                    postStatus = LibraryStatus.StaleGeneration;
            }
            if (postStatus != LibraryStatus.Success)
            {
                OriginalStatus = postStatus;
                return NativeLibraryGameRegistry.Unavailable;
            }
            if (work.Rejected)
            {
                OriginalStatus = LibraryStatus.Rejected;
                return NativeLibraryGameRegistry.Unavailable;
            }
            if (!codec.TryWriteReturn(frame, work.Value))
            {
                OriginalStatus = LibraryStatus.InvalidResponse;
                runtime.Fail(member, LibraryStatus.InvalidResponse);
                return NativeLibraryGameRegistry.ErrFaulted;
            }
            OriginalStatus = LibraryStatus.Success;
            OriginalValue = work.Value;
            return NativeLibraryGameRegistry.Ok;
        }
    }

    private struct BeforeWork<T, R>(Member<T, R> member, Link link, Func<T, LibraryGameChange<T, R>> handler, T request) : IOwnedWork
    {
        internal LibraryGameChange<T, R> Change;
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            try { Change = handler(request); }
            catch (Exception) { Threw = true; }
        }
    }

    private struct OverrideWork<T, R>(Member<T, R> member, Link link,
        Func<T, LibraryOriginal<T, R>, LibraryAnswer<R>> handler, T request,
        LibraryOriginal<T, R> original, OriginalGate<T, R> gate) : IOwnedWork
    {
        internal LibraryAnswer<R> Answer;
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            gate.Activate(t_count);
            try { Answer = handler(request, original); }
            catch (Exception) { Threw = true; }
            finally { gate.Close(); }
        }
    }

    private struct OriginalWork<T, R>(Invocation<T, R>? right, Member<T, R> member, Participant caller,
        Func<T, LibraryAnswer<R>> implementation, T request) : IOwnedWork
    {
        internal bool Accepted, Rejected, Faulted;
        internal LibraryStatus FaultStatus;
        internal R Value = default!;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with
            {
                Owner = member.Provider,
                Caller = caller,
                Active = member,
                Admission = right,
                ReadOnly = t_frame.ReadOnly || member.Query,
            });
            LibraryAnswer<R> reply;
            try { reply = implementation(request); }
            catch (Exception)
            {
                Faulted = true;
                FaultStatus = LibraryStatus.ProviderFault;
                return;
            }
            if (reply.Status == LibraryStatus.Rejected) Rejected = true;
            else if (reply.Status == LibraryStatus.Success && member.ValidValue!(reply.Value))
            {
                Accepted = true;
                Value = reply.Value;
            }
            else
            {
                Faulted = true;
                FaultStatus = LibraryStatus.InvalidResponse;
            }
        }
    }

    private struct AfterWork<T, R>(Member<T, R> member, Link link, LibraryGameAfter<T, R> handler, T request, R reply) : IOwnedWork
    {
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with { Owner = link.User, Caller = member.Provider, Admission = link });
            try { handler(request, reply); }
            catch (Exception) { Threw = true; }
        }
    }

    private struct ObserveWork<T, R>(Member<T, R> member, Link link, LibraryGameObserve<T, R> handler, T request, R reply) : IOwnedWork
    {
        internal bool Threw;

        public void Run()
        {
            using var entry = new FrameScope(t_frame with
            {
                Owner = link.User,
                Caller = member.Provider,
                ReadOnly = true,
                Admission = link,
            });
            try { handler(request, reply); }
            catch (Exception) { Threw = true; }
        }
    }

    private sealed class OriginalGate<T, R>(LibraryRuntime runtime, Invocation<T, R>? right, Member<T, R> member,
        Func<T, LibraryAnswer<R>> implementation, Link winner, int threadId) : ILibraryOriginal<T, R>
    {
        private int _overrideStackCount;
        private bool _closed;
        private bool _consumed;

        internal bool OriginalEntered;
        internal LibraryStatus OriginalStatus = LibraryStatus.Unavailable;
        internal R OriginalValue = default!;

        internal void Activate(int stackCount) => _overrideStackCount = stackCount;
        internal void Close() => Volatile.Write(ref _closed, true);

        public LibraryAnswer<R> Invoke(T request)
        {
            if (Volatile.Read(ref _closed) || Environment.CurrentManagedThreadId != threadId)
                return default;
            if (LibraryExecution.InObservation || !Authenticated(winner.User) ||
                t_count != _overrideStackCount || !ReferenceEquals(t_frame.Admission, winner))
                return default;
            if (_consumed || !member.ValidInput(request))
                return default;
            lock (runtime._gate)
            {
                if (member.Faulted || t_frame.Inputs is { Current: false })
                    return default;
                if (winner.Removed || !winner.User.Ready || !member.Provider.Ready ||
                    runtime.WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                    return default;
            }

            _consumed = true;
            OriginalEntered = true;
            var work = new OriginalWork<T, R>(right, member, winner.User, implementation, request);
            OwnedWork<OriginalWork<T, R>>.Invoke(member.Provider, ref work);

            if (work.Faulted)
            {
                OriginalStatus = work.FaultStatus;
                runtime.Fail(member, work.FaultStatus);
                return default;
            }
            LibraryStatus postStatus = LibraryStatus.Success;
            lock (runtime._gate)
            {
                if (t_frame.Inputs is { Current: false })
                    postStatus = LibraryStatus.Unavailable;
                else if (runtime.WorldFor(member.Role).Epoch != t_frame.Epoch ||
                    !member.Provider.Ready || !winner.User.Ready || winner.Removed ||
                    t_frame.Path is { Current: false } || CheckCallPath() != LibraryStatus.Success)
                    postStatus = LibraryStatus.StaleGeneration;
            }
            if (postStatus != LibraryStatus.Success)
            {
                OriginalStatus = postStatus;
                return default;
            }
            if (work.Rejected)
            {
                OriginalStatus = LibraryStatus.Rejected;
                return LibraryAnswer<R>.Reject();
            }
            OriginalStatus = LibraryStatus.Success;
            OriginalValue = work.Value;
            return LibraryAnswer<R>.Accept(work.Value);
        }
    }

    internal sealed partial class Participant
    {
        internal bool CatalogAttached;

        internal bool HasGameFunctions => Members.Values.Any(static m => m.GameFunction);

        internal LibraryGameRow[] SnapshotGameFunctions()
        {
            lock (runtime._gate)
            {
                if (!Published) return [];
                List<LibraryGameRow>? rows = null;
                foreach (var member in Members.Values)
                {
                    if (!member.GameFunction) continue;
                    (rows ??= []).Add(BuildGameRowLocked(member));
                }
                if (rows is null) return [];
                if (rows.Count > 1) rows.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
                return rows.ToArray();
            }
        }

        private LibraryGameRow BuildGameRowLocked(Member member)
        {
            string[] subArray = [];
            string[] ovArray = [];
            bool available = Ready && member.AdapterStatus == LibraryStatus.Success;
            if (!member.Faulted && available)
            {
                List<(long Serial, string Owner)>? ordered = null;
                foreach (var link in member.Links)
                {
                    if (link.Removed || link.Handler is null || !link.User.Ready) continue;
                    (ordered ??= []).Add((link.Serial, link.User.Id));
                }
                foreach (var nat in member.NativeLinks)
                {
                    if (nat.Removed || nat.Faulted) continue;
                    (ordered ??= []).Add((nat.Serial, nat.OwnerName));
                }
                if (ordered is not null)
                {
                    if (ordered.Count > 1) ordered.Sort(static (a, b) => a.Serial.CompareTo(b.Serial));
                    subArray = new string[ordered.Count];
                    for (var i = 0; i < ordered.Count; i++) subArray[i] = ordered[i].Owner;
                }

                List<string>? overrides = null;
                foreach (var item in member.GameOverrides)
                {
                    if (item.Native is { } nat)
                    {
                        if (nat.Removed || nat.Faulted) continue;
                        (overrides ??= []).Add(nat.OwnerName);
                    }
                    else if (item.Typed is { } link)
                    {
                        if (link.Removed || link.Handler is null || !link.User.Ready) continue;
                        (overrides ??= []).Add(link.User.Id);
                    }
                }
                if (overrides is not null) ovArray = overrides.ToArray();
            }

            var state = member.Faulted ? "faulted"
                : !available ? "unavailable"
                : subArray.Length > 0 ? "hooked"
                : "resolved";
            var version = member.Declaration.Version?.ToString() ?? Mod.Manifest.Version;
            return new LibraryGameRow(
                member.Declaration.Id,
                Id,
                version,
                member.Role,
                member.ModeNames.ToArray(),
                state,
                subArray,
                ovArray);
        }
    }
}
