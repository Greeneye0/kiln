// SPDX-License-Identifier: MIT
namespace Kiln.Host;

internal sealed partial class LibraryRuntime
{
    // Only the core knows which world is actually stepping between the host's Pre and Post.
    // Test hosts without a matching proof cannot open game-initiated dispatch.
    internal Func<LibraryRole, ulong, bool>? GameSession { get; set; }

    internal sealed partial class Participant
    {
        public LibraryStatus RunGameCallback<TCallback>(LibraryRole role, ref TCallback callback)
            where TCallback : struct, ILibraryOwnedCallback =>
            Runtime.EnterGameCallback(this, role, ref callback);
    }

    private struct GameWork<TCallback>(Frame frame, LibraryWorld world, TCallback callback) : IOwnedWork
        where TCallback : struct, ILibraryOwnedCallback
    {
        internal TCallback Callback = callback;
        public void Run()
        {
            using var entry = new FrameScope(frame);
            Callback.Invoke(world);
        }
    }

    private LibraryStatus EnterGameCallback<TCallback>(Participant owner, LibraryRole role, ref TCallback callback)
        where TCallback : struct, ILibraryOwnedCallback
    {
        if (role is not (LibraryRole.Authority or LibraryRole.Client)) return LibraryStatus.WrongRole;
        if (LibraryExecution.InObservation || TaskExecutionScope.Current is not null || TaskExecutionScope.InMenuHop)
            return LibraryStatus.WrongThread;
        if (!ReferenceEquals(ModContext.CurrentMod, owner.Mod.ModContext)) return LibraryStatus.UnauthorizedOrigin;
        if (ModAttribution.FlowedMod is { } flowed && !ReferenceEquals(flowed, owner.Mod.ModContext))
            return LibraryStatus.UnauthorizedOrigin;

        GameWork<TCallback> work;
        lock (_gate)
        {
            if (owner.Closing || !owner.Mod.ModContext.Alive || owner.Mod.ModContext.Unloading ||
                !_owners.TryGetValue(owner.Id, out var live) || live != owner)
                return LibraryStatus.StaleGeneration;
            if (!owner.Ready) return LibraryStatus.Pending;
            if (role == LibraryRole.Authority && owner.Mod.Manifest.Side == ManifestSide.Client ||
                role == LibraryRole.Client && owner.Mod.Manifest.Side == ManifestSide.Server)
                return LibraryStatus.WrongRole;
            var world = WorldFor(role);
            if (world.Id is null || world.Thread == 0) return LibraryStatus.Pending;
            if (world.Thread != Environment.CurrentManagedThreadId) return LibraryStatus.WrongThread;
            if (t_frame.Depth >= DepthLimit) return LibraryStatus.DepthExceeded;
            if (t_count != 0)
            {
                // TypedHooks temporarily attributes a nested entry to its provider. Keep the
                // caller's effect restrictions and never revive a retired/suspended call path.
                if (!LibraryExecution.Verified || t_frame.Setup || t_frame.Owner.Runtime != this ||
                    !ReferenceEquals(ModAttribution.FlowedMod, owner.Mod.ModContext))
                    return LibraryStatus.UnauthorizedOrigin;
                if (t_frame.Role != role) return LibraryStatus.WrongRole;
                if (t_frame.Inputs is { Current: false }) return LibraryStatus.Unavailable;
                if (t_frame.Epoch != world.Epoch || !t_frame.Owner.Ready || t_frame.Path is { Current: false } ||
                    CheckCallPath() != LibraryStatus.Success)
                    return LibraryStatus.StaleGeneration;
            }
            if (GameSession is not { } current) return LibraryStatus.Unavailable;
            if (!current(role, world.Token)) return LibraryStatus.StaleGeneration;
            var frame = new Frame(owner, t_frame.Owner, t_frame.Origin ?? owner.Id, role, world.Epoch, false,
                t_frame.ReadOnly || LibraryExecution.ReadOnly, t_frame.Depth + 1, Path: t_frame.Path, Inputs: t_frame.Inputs);
            work = new(frame, new LibraryWorld(LibraryStatus.Success, owner.Stamp, world.Epoch, role), callback);
            owner.Inside++;
        }
        try
        {
            OwnedWork<GameWork<TCallback>>.Invoke(owner, ref work);
            return LibraryStatus.Success;
        }
        finally
        {
            callback = work.Callback;
            lock (_gate) owner.Inside--;
        }
    }
}
