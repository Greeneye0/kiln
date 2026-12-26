// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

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
                if (Stack.Remove(this)) Sync();
            }
        }
    }

    private static readonly List<Lease> Stack = [];
    private static Picture? _picture;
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
                Stack.Add(lease);
                try { Sync(); }
                catch { lease.Dispose(); throw; }
            }
        }
        if (owner == null) Install();
        else if (!owner.TryRegister(Install, lease.Dispose, lease.Dispose)) return UiModCalls.Nothing();
        return lease;
    }

    private static void Sync()
    {
        if ((Stack.Count > 0) == (_picture != null)) return;
        var prev = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var scope = ModAttribution.WithoutModFlow();
            if (Stack.Count != 0)
            {
                UiEngine.EnsureStarted();
                _picture = new Picture();
                Client.Tick += Tick;
                UiEngine.FrameHandlers.Add(Draw);
            }
            else
            {
                UiEngine.FrameHandlers.Remove(Draw);
                Client.Tick -= Tick;
                _picture?.Hide();
                _picture = null;
            }
            UiEngine.Recount();
        }
        finally { ModContext.CurrentMod = prev; }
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
                Sync();
                return;
            }
            if (InPlay()) _picture.Capture(Stack[^1].Player);
            else _picture.Hide();
        }
    }

    private static void Draw(UiDraw ui)
    {
        lock (Stack)
        {
            if (_picture == null) return;
            if (!Current())
            {
                Stack.Clear();
                Sync();
                return;
            }
            if (!InPlay()) _picture.Hide();
            else _picture.Draw((int)ui.Width, (int)ui.Height, Stack[^1].Tint);
        }
    }

    private sealed class Picture
    {
        private readonly SilhouetteMask _mask = new();
        private readonly Matrix4x4[] _joints = new Matrix4x4[256];
        private Guid[] _models = [];
        private Task<SkinMesh[]>? _meshes;
        private Vector3[] _vertices = [];
        private Matrix4x4 _world;
        private WorldPosition _position;
        private long _when;
        private WorldFaceBatch? _batch;
        private bool _watch;

        private void Clear()
        {
            _batch?.Dispose();
            _batch = null;
            _when = 0;
        }

        internal void Hide()
        {
            if (_watch) PreviewNative.Pose(null);
            _watch = false;
            Clear();
        }

        internal void Capture(EntityId player)
        {
            PreviewNative.Snapshot frame = default;
            frame.Size = (uint)sizeof(PreviewNative.Snapshot);
            _watch = true;
            if (!PreviewNative.Pose(&frame) || frame.Player != player.Value ||
                frame.JointCount is 0 or > 256 || frame.ModelCount is 0 or > 64)
            {
                Clear();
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
                Clear();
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
            if (_when == 0 || Environment.TickCount64 - _when > 500 || !camera.Valid || width <= 0 || height <= 0 ||
                _meshes is not { IsCompletedSuccessfully: true } || !Render.FaceDepthAvailable)
            {
                Clear();
                return;
            }
            var origin = camera.Position;
            var pos = new Vector3((float)(_position.X - origin.X), (float)(_position.Y - origin.Y), (float)(_position.Z - origin.Z));
            var view = _world * Matrix4x4.CreateTranslation(pos) * Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(camera.Rotation));
            _mask.Begin(camera, width, height);
            foreach (var part in _meshes.Result)
            {
                int n = part.Vertices.Length;
                if (_vertices.Length < n) _vertices = new Vector3[n];
                var vertices = _vertices.AsSpan(0, n);
                part.Skin(_joints, view, vertices);
                _mask.Add(vertices, part.Indices);
            }
            var edges = _mask.Edges(tint);
            var opts = new WorldFaceOptions { Origin = origin, DepthBias = 0, DepthBiasPerMetre = 0, Depth = WorldFaceDepth.Tested };
            if (_batch == null)
            {
                if (!edges.IsEmpty) _batch = Render.CreateFaces(edges, opts, "Local invisibility outline");
            }
            else if (_batch.SetOptions(opts) != WorldFaceBatchReason.None || _batch.SetFaces(edges) != WorldFaceBatchReason.None)
                Clear();
        }
    }
}
