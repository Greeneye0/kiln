// SPDX-License-Identifier: MIT
// Room for a second view of the world (kiln.render view_room, 1.0; docs/kiln/render.md "Room for a second view").
namespace Kiln;

/// <summary>Whether a second view of the world can be there (<see cref="ViewRoom"/>). Since 1.0.</summary>
public enum ViewRoomState
{
    /// <summary>No mod asked for one when the game started: the game started as it always does.</summary>
    None = 0,
    /// <summary>The game started with room for one. There is no world yet.</summary>
    Waiting = 1,
    /// <summary>There is room in this world now, or a second view is there already.</summary>
    Ready = 2,
    /// <summary>It is not possible now: see <see cref="ViewRoom.Reason"/> and <see cref="ViewRoom.Detail"/>.</summary>
    Off = 3,
}

/// <summary>What is in the way of a second view of the world (<see cref="ViewRoom"/>). Since 1.0.</summary>
public enum ViewRoomReason
{
    /// <summary>Nothing.</summary>
    None = 0,
    /// <summary>The request arrived too late. Put it in a content file before restarting the game.</summary>
    NeedsRestart = 1,
    /// <summary>This client, game build or Kiln can't do it (always so on a dedicated server).</summary>
    Unsupported = 2,
    /// <summary>The game's own view of the world is not built the way Kiln knows it.</summary>
    Layout = 3,
    /// <summary>There is no world yet.</summary>
    NoWorld = 4,
    /// <summary>No scene is available for another view. Character previews and second views share the renderer's scenes.</summary>
    Scenes = 5,
    /// <summary>Too few of the game's task queues are free in this world.</summary>
    TaskQueues = 6,
    /// <summary>The game draws no further view in a frame. A view past that number stays empty without a word from the game.</summary>
    DrawLimit = 7,
    /// <summary>A second view hung this graphics card with the upscaler the game uses now. The player can allow it
    /// (<c>graphics.secondView</c> in kiln.json).</summary>
    GraphicsCard = 8,
    /// <summary>The player switched second views off (<c>graphics.secondView</c> in kiln.json).</summary>
    SwitchedOff = 9,
    /// <summary>This PC has too little free memory for a second view now. Closing another program can be enough.</summary>
    Memory = 10,
    /// <summary>Only for a <see cref="RenderView"/>: its render texture ended, or takes no pictures of the world now.</summary>
    Texture = 11,
    /// <summary>Only for a <see cref="RenderView"/>: the graphics card stopped answering. Nothing more is drawn until the game
    /// starts again.</summary>
    GraphicsLost = 12,
    /// <summary>For a <see cref="RenderView"/>, Kiln retries a refusal. A caught fault ends all second views until the game restarts.</summary>
    Failed = 13,
}

/// <summary>Room for a second view of the world on this client (<see cref="Render.ViewRoom"/>). The game makes its scenes, task
/// queues and fog tiles once, while it starts, and only for its own views, so a mod asks for the room in
/// <c>limits.sceneViews</c> before the start. Since 1.0.</summary>
public sealed record ViewRoom
{
    /// <summary>Whether a second view can be there now.</summary>
    public ViewRoomState State { get; init; }
    /// <summary>What is in the way, if anything.</summary>
    public ViewRoomReason Reason { get; init; }
    /// <summary>What is in the way, in words a player understands. Empty when nothing is.</summary>
    public string Detail { get; init; } = "";
    /// <summary>A short name for the state, for a log line or a debug window.</summary>
    public string DisplayName => Reason == ViewRoomReason.None ? State.ToString() : $"{State} ({Reason})";
    /// <summary>The second views this start was asked to make room for (<c>limits.sceneViews</c>).</summary>
    public int Requested { get; init; }
    /// <summary>The latest request, including edits made after startup. Only requests present before the next start can take
    /// effect then. An edit in OnRegistry always arrives too late.</summary>
    public int NextStart { get; init; }
    /// <summary>The second views that can be there at the same time now, <see cref="Views"/> of them included. All mods share
    /// them.</summary>
    public int Room { get; init; }
    /// <summary>The second views that are there: being made, live, or not yet given back by the game.</summary>
    public int Views { get; init; }
    /// <summary>The character previews of mods that hold one of the renderer's scenes.</summary>
    public int Previews { get; init; }
    /// <summary>Scene capacity including the game's own two. The initial estimate can fall when the world loads. Zero means unknown.</summary>
    public int Scenes { get; init; }
    /// <summary>The game's task queues in this world. 0: not known.</summary>
    public int TaskQueues { get; init; }
    /// <summary>How many of the task queues are in use now.</summary>
    public int TaskQueuesInUse { get; init; }
    /// <summary>The most views the game draws in one frame, its own included. 0: not known.</summary>
    public int ViewsPerFrame { get; init; }
    /// <summary>The fog has room for a second view's own fog.</summary>
    public bool FogRoom { get; init; }
    /// <summary>The memory the second views' own terrain takes now, in bytes. 0 again once the game has given back the last of
    /// them.</summary>
    public long TerrainBytes { get; init; }
    /// <summary>The total bytes requested in successful retries from general memory since startup, including blocks already returned.</summary>
    public long MovedBytes { get; init; }
    /// <summary>How many requests succeeded on the second try since startup.</summary>
    public int MovedRequests { get; init; }
    /// <summary>How many eligible requests stayed empty, including retries skipped to protect memory or avoid waiting.</summary>
    public int FailedRequests { get; init; }
}

public static partial class Render
{
    /// <summary>The sigdb feature behind <see cref="ViewRoom"/>: Kiln found every start-up number a second view of the world
    /// needs on this game build. Since 1.0.</summary>
    public const string ViewRoomCapability = "render.scene_views";

    /// <summary>Room for a second view of the world, as it is now (<see cref="Kiln.ViewRoom"/>). With no mod asking for one it
    /// reads <see cref="ViewRoomState.None"/>, and nothing of the game was changed. A few reads of the game's memory. Since
    /// 1.0.</summary>
    [AnyThread]
    public static unsafe ViewRoom ViewRoom
    {
        get
        {
            if (RenderNative.ReadViews() is not { } v)
                return new ViewRoom
                {
                    State = ViewRoomState.Off, Reason = ViewRoomReason.Unsupported,
                    Detail = UiCaps.DedicatedServer ? "a dedicated server draws no world" : "this Kiln can't make room for a second view",
                };
            return new ViewRoom
            {
                State = (ViewRoomState)v.State, Reason = (ViewRoomReason)v.Reason, Detail = RenderNative.Text(v.Detail, 200),
                Requested = (int)v.Requested, NextStart = (int)v.NextStart, Room = (int)v.Room, Views = (int)v.Held,
                Previews = (int)v.Previews, Scenes = (int)v.Scenes, TaskQueues = (int)v.Queues, TaskQueuesInUse = (int)v.QueuesUsed,
                ViewsPerFrame = v.DrawnLimit == 0 ? 0 : (int)v.DrawnLimit + 1, FogRoom = v.Fog != 0,
                TerrainBytes = (long)v.TerrainBytes, MovedBytes = (long)v.MovedBytes, MovedRequests = (int)v.Moved,
                FailedRequests = (int)v.Empty,
            };
        }
    }
}
