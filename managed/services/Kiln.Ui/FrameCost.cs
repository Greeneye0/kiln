// SPDX-License-Identifier: MIT
// What a frame costs (kiln.render work_read, 1.0; docs/kiln/render.md "What a frame costs").
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What one finished frame of the game cost (<see cref="Render.ReadFrameCost"/>). All numbers are of the same
/// frame, two or three frames back: the graphics card has to finish it first. Since 1.0.</summary>
/// <param name="Ready">A frame has been measured. False: the times are zero and <paramref name="Detail"/> says why, or that
/// measuring has just begun.</param>
/// <param name="Frame">The game's number of that frame, the count of <see cref="Render.GpuFrames"/>. The same number means
/// the same measurement.</param>
/// <param name="Graphics">The sum of the frame's timed graphics queue lists. It excludes separate compute queue work.
/// Null when it is not
/// known, for example in a frame with more command lists than the game has stamps for.</param>
/// <param name="Pictures">Processor time in Kiln, handing over pictures of the world (<see cref="RenderTexture.CaptureWorld"/>).</param>
/// <param name="Copies">Processor time in Kiln, recording the copies of those pictures.</param>
/// <param name="Meshes">Processor time in Kiln, drawing mods' meshes (<see cref="Render.DrawMesh"/>).</param>
/// <param name="Views">Processor time in Kiln, running second views of the world, without the game's own drawing of them.</param>
/// <param name="Detail">Why a number is missing, in words; empty when none is. Never null from
/// <see cref="Render.ReadFrameCost"/>.</param>
public readonly record struct FrameCost(bool Ready, long Frame, TimeSpan? Graphics, TimeSpan Pictures, TimeSpan Copies,
    TimeSpan Meshes, TimeSpan Views, string Detail)
{
    /// <summary>Kiln's processor time, all four parts together.</summary>
    public TimeSpan KilnTotal => Pictures + Copies + Meshes + Views;

    /// <summary>The graphics command lists of the frame that carry the game's time stamps. The game has room for 256 a frame;
    /// above that <see cref="Graphics"/> is null. Above 128 the game's own frame time, which steers its dynamic resolution, is
    /// wrong. Zero when it is not known.</summary>
    public int CommandLists { get; init; }
}

/// <summary>What the last measured drawing of a second view cost (<see cref="RenderView.ReadCost"/>). Since 1.0.</summary>
/// <param name="Ready">A drawing has been measured.</param>
/// <param name="Frame">The game's number of the frame it was drawn in, the count of <see cref="Render.GpuFrames"/>. The same
/// number means the same measurement.</param>
/// <param name="Graphics">The graphics card's work for the drawing, from the game's own time stamps. Null when it is not
/// known.</param>
/// <param name="CommandLists">How many of the frame's stamped command lists belong to the drawing.</param>
/// <param name="WholeFrame">The newest finished frame as <see cref="Render.ReadFrameCost"/> gives it. It is the frame of the
/// drawing only when both numbers are the same: most frames have no drawing of the view.</param>
/// <param name="Detail">Why a number is missing, in words; empty when none is.</param>
public readonly record struct RenderViewCost(bool Ready, long Frame, TimeSpan? Graphics, int CommandLists, FrameCost WholeFrame,
    string Detail)
{
    /// <summary>Game frame of the latest drawing's counts, zero before the first. It can be newer than the graphics timing.</summary>
    public long ContentFrame { get; init; }
    /// <summary>Furniture, props and placed objects.</summary>
    public RenderViewCount Objects { get; init; }
    /// <summary>Plant visibility in matching zones.</summary>
    public RenderViewCount Plants { get; init; }
    /// <summary>Players, villagers and creatures, each counted once regardless of its number of parts.</summary>
    public RenderViewCount Actors { get; init; }
}

/// <summary>Work on one kind of content for the latest drawing, independent of graphics timing. Since 1.0.</summary>
/// <param name="Processor">Processor time spent on this part of the drawing.</param>
/// <param name="Shown">Present in the view's scene, before the game tests what the lens can see.</param>
/// <param name="Waiting">Known work carried to another drawing. A search in progress may find more.</param>
/// <param name="Omitted">Left out during this drawing.</param>
/// <param name="Failed">Failed attempts during this drawing.</param>
/// <param name="Removed">Copies retired during this drawing.</param>
/// <param name="Reasons">All the reasons for waiting or leaving something out.</param>
/// <param name="Scanned">How many entries Kiln examined in the search.</param>
public readonly record struct RenderViewCount(TimeSpan Processor, int Shown, int Waiting, int Omitted, int Failed,
    int Removed, RenderViewOmission Reasons, int Scanned);

/// <summary>Why part of a second view is missing or waiting. Several can apply at once. Since 1.0.</summary>
[Flags]
public enum RenderViewOmission
{
    /// <summary>No reason recorded.</summary>
    None = 0,
    /// <summary>Switched off in the view's settings.</summary>
    Disabled = 1,
    /// <summary>The game build lacks a required function or field.</summary>
    Missing = 2,
    /// <summary>A table, handle or model could no longer be used.</summary>
    Invalid = 4,
    /// <summary>The requested count or a game table is full.</summary>
    Full = 8,
    /// <summary>Work waits for another drawing to stay within the time allowance.</summary>
    Budget = 16,
    /// <summary>An actor's cloth could not be drawn safely.</summary>
    Cloth = 32,
    /// <summary>An actor has too many model parts.</summary>
    Parts = 64,
    /// <summary>A pose was missing or could not be applied.</summary>
    Pose = 128,
    /// <summary>The local player is excluded or could not be identified.</summary>
    Local = 256,
    /// <summary>Beyond the distance set for the view.</summary>
    Distance = 512,
    /// <summary>There was no memory for this content.</summary>
    Allocation = 1024,
    /// <summary>The search for nearby content continues on a later drawing.</summary>
    Scanning = 2048,
}

public static partial class Render
{
    /// <summary>The game's own time stamps, for <see cref="FrameCost.Graphics"/>: the sigdb feature that finds them. Without
    /// it <see cref="ReadFrameCost"/> still has Kiln's processor time. Since 1.0.</summary>
    public const string FrameCostCapability = "render.work_time";

    /// <summary>What the newest finished frame cost: the graphics card's work for the whole frame and Kiln's processor time by
    /// part. The first call starts the measuring and answers not <see cref="FrameCost.Ready"/>; ask again in the next frames.
    /// Measuring ends about two seconds after the last call, and costs nothing while nobody asks. Never waits for the
    /// graphics card. Client only. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static FrameCost ReadFrameCost()
    {
        if (!ModContext.TryReader("Render.ReadFrameCost", Assembly.GetCallingAssembly(), out _)) return NoCost(UiModCalls.Unloaded);
        return CostOf(0, out _);
    }

    internal static FrameCost NoCost(string why) => new(false, 0, null, default, default, default, default, why);

    internal static FrameCost CostOf(ulong view, out RenderNative.Work w)
    {
        w = default;
        if (!RenderNative.HasPictures)
            return NoCost(UiCaps.DedicatedServer ? "a dedicated server draws no frames"
                : !RenderNative.Available ? "kiln.render is not here"
                : "kiln.render cannot measure frames (older than 1.0)");
        var rc = RenderNative.ReadWork(view, ref w, out var detail);
        if (rc != 0 || w.State == 0)
        {
            w = default;
            return NoCost(detail.Length > 0 ? detail : $"kiln.render could not measure the frame (result {rc})");
        }
        return new(true, (long)w.Frame, w.GpuNs < 0 ? null : Span(w.GpuNs), Span(w.PicturesNs), Span(w.CopiesNs),
            Span(w.MeshesNs), Span(w.ViewsNs), detail) { CommandLists = (int)w.Pairs };
    }

    internal static TimeSpan Span(long ns) => TimeSpan.FromTicks(Math.Max(0, ns) / TimeSpan.NanosecondsPerTick);
}
