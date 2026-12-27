// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using State = Kiln.LocalSilhouetteState;

namespace Kiln;

/// <summary>Progress of the local outline. Drawn means the last frame submitted the faces, which can still be occluded. Since 1.0.</summary>
public enum LocalSilhouetteState
{
    /// <summary>No mod asks for an outline.</summary>
    Inactive,
    /// <summary>The player is in a menu or on a loading screen.</summary>
    NotInPlay,
    /// <summary>The player can be seen, so there is nothing to outline.</summary>
    NotInvisible,
    /// <summary>This version of the game doesn't give the player's pose.</summary>
    PoseUnavailable,
    /// <summary>No recent pose of the player yet.</summary>
    WaitingForPose,
    /// <summary>The player's models are still loading.</summary>
    WaitingForModels,
    /// <summary>None of the player's models could be read.</summary>
    NoModels,
    /// <summary>The camera isn't known in this frame.</summary>
    NoCamera,
    /// <summary>The player is outside the picture.</summary>
    OutOfView,
    /// <summary>The outline is ready and waits for the next frame.</summary>
    WaitingForDraw,
    /// <summary>The last frame drew the outline. Something can still stand in front of it.</summary>
    Drawn,
    /// <summary>The graphics card or the renderer couldn't draw it.</summary>
    RendererUnavailable,
}

public static partial class Ui
{
    public static partial class World
    {
        /// <summary>Outline the local player's pose while invisible. Alpha sets strength (1 to 255).
        /// The newest request wins until disposed. Death, leaving the world and unloading the mod end it.
        /// Nothing is sent to other players. Since 1.0.</summary>
        [ClientOnly, AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        public static IDisposable LocalSilhouette(Color tint) =>
            ModContext.TryCaller("Ui.World.LocalSilhouette", Assembly.GetCallingAssembly(), out var mod)
                ? LocalSilhouettes.Add(tint, mod) : UiModCalls.Nothing();

        /// <summary>The current local request, including a request from the server, or null.
        /// Only drawn when the player is invisible. Since 1.0.</summary>
        [ClientOnly, AnyThread]
        public static Color? LocalSilhouetteTint => LocalSilhouettes.Top;

        /// <summary>Whether the outline drew in the last frame, or what it is waiting for. Since 1.0.</summary>
        [ClientOnly, AnyThread]
        public static LocalSilhouetteState LocalSilhouetteStatus => LocalSilhouettes.Status;
    }
}

// Installation belongs to Kiln. A client mod and the optional server channel share the one watch and batch.
internal static unsafe class LocalSilhouettes
{
    private sealed class Lease(Color tint, uint world, EntityId player) : IDisposable
    {
        internal readonly Color Tint = tint;
        internal readonly uint World = world;
        internal readonly EntityId Player = player;
        public void Dispose()
        {
            lock (Stack)
            {
                if (Stack.Remove(this)) StopIfEmpty();
            }
        }
    }

    private static readonly List<Lease> Stack = [];
    private static Picture? _picture;
    internal static State Status { get { lock (Stack) return _picture?.Status ?? State.Inactive; } }
    internal static bool Drawing { get { lock (Stack) return _picture != null; } }
    internal static Color? Top { get { lock (Stack) return Stack.Count == 0 ? null : Stack[^1].Tint; } }

    internal static IDisposable AddServer(Color tint) => Add(tint, null);
    internal static IDisposable Add(Color tint, ModContext? owner)
    {
        if (tint.A == 0) throw new ArgumentException("Use a nonzero alpha for the outline", nameof(tint));
        if (!Client.Available || !Client.InGame || !Client.HasLocalPlayer) return UiModCalls.Nothing();
        var lease = new Lease(tint, Client.ClientWorldSession, Client.LocalPlayer);
        void Install()
        {
            lock (Stack)
            {
                if (!ModContext.TryCaller("Ui.World.LocalSilhouette", out var threadOwner)) return;
                Stack.Add(lease);
                try { Start(threadOwner); }
                catch { lease.Dispose(); throw; }
            }
        }
        if (owner == null) Install();
        else if (!owner.TryRegister(Install, lease.Dispose, lease.Dispose)) return UiModCalls.Nothing();
        return lease;
    }

    // Only the lease belongs to the caller. Neither its thread nor its asynchronous flow
    // may own the shared handlers after a second request has arrived.
    private static void Start(ModContext? threadOwner)
    {
        if (_picture != null) return;
        ModContext.CurrentMod = null;
        try
        {
            using var scope = ModAttribution.WithoutModFlow();
            UiEngine.EnsureStarted();
            _picture = new Picture();
            Client.Tick += Tick;
            UiEngine.FrameHandlers.Add(Draw);
            UiEngine.Recount();
        }
        finally { ModContext.CurrentMod = threadOwner; }
    }

    // Removing Kiln's own handlers must still work during a mod's retirement.
    private static void StopIfEmpty()
    {
        if (Stack.Count != 0 || _picture == null) return;
        UiEngine.FrameHandlers.Remove(Draw);
        Client.Tick -= Tick;
        _picture.Hide();
        _picture = null;
        UiEngine.Recount();
    }

    private static bool Current() => Client.Available && Client.InGame && Client.HasLocalPlayer &&
        Client.ClientWorldSession == Stack[^1].World && Client.LocalPlayer == Stack[^1].Player;
    private static bool InPlay() => !Ui.Screens.Available || Ui.Screens.Current.Kind == ScreenKind.InGame;
    private static void Tick(in TickInfo tick)
    {
        lock (Stack)
        {
            if (_picture == null) return;
            if (!Current() || PlayerStates.Check(Stack[^1].Player, PlayerStateId.Dead) == true)
            {
                Stack.Clear();
                StopIfEmpty();
                return;
            }
            if (InPlay()) _picture.Capture(Stack[^1].Player);
            else _picture.Hide();
        }
    }

    private static void Draw(UiDraw ui)
    {
        Picture picture;
        Color tint;
        lock (Stack)
        {
            if (_picture == null) return;
            if (!Current())
            {
                Stack.Clear();
                StopIfEmpty();
                return;
            }
            if (!InPlay()) { _picture.Hide(); return; }
            picture = _picture;
            tint = Stack[^1].Tint;
        }
        picture.Draw((int)ui.Width, (int)ui.Height, tint);
    }

    internal static WorldFaceDepth Depth(bool available) =>
        available ? WorldFaceDepth.TestedOrPlain : WorldFaceDepth.Plain;

    internal static State MissingPose(int result, uint player) =>
        result == 3 ? State.PoseUnavailable : player == 0 ? State.NotInvisible : State.WaitingForPose;

    private sealed class Picture
    {
        private readonly SilhouetteMask _mask = new();
        private readonly Matrix4x4[] _joints = new Matrix4x4[256];
        private Guid[] _models = [];
        private Task<SkinMesh[]>? _meshes;

        private Matrix4x4 _world;
        private WorldPosition _position;
        private long _when;
        private WorldFaceBatch? _batch;
        private bool _watch;

        private uint _revision, _logged;
        internal State Status { get; private set; } = State.WaitingForPose;

        private void Report(State status)
        {
            Status = status;
            uint bit = 1u << (int)status;
            if ((_logged & bit) != 0 || status is State.Drawn or State.Inactive) return;
            _logged |= bit;
            UiEngine.Log(LogLevel.Info, $"Local invisibility outline: {status}");
        }

        private void Clear(State reason)
        {
            ++_revision;
            Report(reason);
            _batch?.Dispose();
            _batch = null;
            _when = 0;
        }

        internal void Hide()
        {
            if (_watch) PreviewNative.Pose(null);
            _watch = false;
            Clear(State.NotInPlay);
        }

        internal void Capture(EntityId player)
        {
            PreviewNative.Snapshot frame = default;
            frame.Size = (uint)sizeof(PreviewNative.Snapshot);
            _watch = true;
            int rc = PreviewNative.Pose(&frame);
            if (rc != 0 || frame.Player != player.Value ||
                frame.JointCount is 0 or > 256 || frame.ModelCount is 0 or > 64)
            {
                Clear(MissingPose(rc, frame.Player));
                return;
            }
            int n = (int)frame.JointCount;
            new ReadOnlySpan<Matrix4x4>(frame.Matrices, n).CopyTo(_joints);
            for (int j = 0; j < n; j++)
            {
                _joints[j].M14 = _joints[j].M24 = _joints[j].M34 = 0;
                _joints[j].M44 = 1;
            }
            _position = new WorldPosition(frame.X, frame.Y, frame.Z);
            _world = Matrix4x4.CreateScale(frame.Scale) * Matrix4x4.CreateFromQuaternion(frame.Rotation);
            var models = new ReadOnlySpan<Guid>(frame.Models, (int)frame.ModelCount);
            if (!_models.AsSpan().SequenceEqual(models))
            {
                Clear(State.WaitingForModels);
                if (_meshes is { IsCompleted: false }) return;
                _models = models.ToArray();
                var ids = _models;
                _meshes = Task.Run(() => Load(ids, n));
            }
            _when = Environment.TickCount64;
        }

        private static SkinMesh[] Load(Guid[] models, int count)
        {
            var parts = new List<SkinMesh>();
            foreach (var model in models.Distinct())
            {
                try { if (SkinMesh.Read(model, count) is { } part) parts.Add(part); }
                catch (Exception e) { UiEngine.Log(LogLevel.Warn, $"Local outline skipped {model}: {e.Message}"); }
            }
            return [.. parts];
        }

        internal void Draw(int width, int height, Color tint)
        {
            var camera = Render.Camera;
            Span<Matrix4x4> pose = stackalloc Matrix4x4[256];
            SkinMesh[] meshes;
            Matrix4x4 view;
            uint revision;
            lock (Stack)
            {
                if (_picture != this || _when == 0) return;
                if (Environment.TickCount64 - _when > 500) { Clear(State.WaitingForPose); return; }
                if (!camera.Valid || width <= 0 || height <= 0) { Clear(State.NoCamera); return; }
                if (_meshes is not { IsCompletedSuccessfully: true }) { Report(State.WaitingForModels); return; }
                meshes = _meshes.Result;
                if (meshes.Length == 0) { Clear(State.NoModels); return; }
                revision = _revision;
                _joints.CopyTo(pose);
                var origin = camera.Position;
                var pos = new Vector3((float)(_position.X - origin.X), (float)(_position.Y - origin.Y), (float)(_position.Z - origin.Z));
                view = _world * Matrix4x4.CreateTranslation(pos) * Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(camera.Rotation));
            }
            // Only this overlay thread owns the raster buffers. The client tick can publish the next pose meanwhile.
            var edges = _mask.Raster(camera, width, height, tint, pose, view, meshes);
            lock (Stack)
            {
                if (_picture != this || _revision != revision || Stack[^1].Tint != tint) return;
                if (edges.IsEmpty) { Clear(State.OutOfView); return; }
                var opts = new WorldFaceOptions { Origin = camera.Position, DepthBias = 0, DepthBiasPerMetre = 0,
                    Depth = Depth(Render.FaceDepthAvailable) };
                if (_batch == null) _batch = Render.CreateFaces(edges, opts, "Local invisibility outline");
                else if (_batch.SetOptions(opts) != WorldFaceBatchReason.None || _batch.SetFaces(edges) != WorldFaceBatchReason.None)
                {
                    Clear(State.RendererUnavailable);
                    return;
                }
                Report(_batch.Shown switch
                {
                    WorldFaceShown.All => State.Drawn,
                    WorldFaceShown.OutOfView => State.OutOfView,
                    WorldFaceShown.NoCamera => State.NoCamera,
                    WorldFaceShown.Ended or WorldFaceShown.Gpu => State.RendererUnavailable,
                    _ => State.WaitingForDraw,
                });
            }
        }
    }
}
