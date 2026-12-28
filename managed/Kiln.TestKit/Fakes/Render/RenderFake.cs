// SPDX-License-Identifier: MIT
// The fake kiln.render (native/core/abi/services/kiln_render.h, v2) under the real Ui.World.Outline of Kiln.Ui (0.2.0-dev.30.3,
// GitHub issue #111): a mod's outline requests are recorded with their entity, colour, pulse, priority and duration, and
// at the start of each step (the next client step, as kiln.render's stage) the native rules decide their state: priority
// then newest per entity, the game's own highlight first unless the player's setting says mods-first, "off" keeps them
// waiting, an entity without a model waits, four colours at once and one more shares the nearest, a duration runs out on the
// harness's virtual time. A test sets the game's side (KilnHarness.Outlines: GameHighlight, HideModel, Setting, Despawn,
// EndWorld) or pins a request's state (SetState). Render textures are RenderTextureFake.cs's. Drawing (RenderFrameEvent) and the camera are not modelled: the draw
// functions do nothing, status and camera answer unavailable, render.camera is offline.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln.TestKit;

internal sealed class RenderFakeState
{
    public sealed class Req
    {
        public ulong Handle, Owner;
        public uint Entity, Rgba, Flags, DurationMs;
        public uint ShownRgba, ShownPulse;
        public int Priority;
        public long Seq, MadeMs;
        public uint State, Reason = RenderFake.Pending, Group, Merged;
        public bool Pinned, Forgotten;
    }

    public readonly object Lock = new();
    public readonly List<Req> All = [];
    public readonly Dictionary<ulong, (ulong Owner, ulong Revision, ulong Submitted,
        uint Stage, uint Depth, uint Motion, int Priority)> Meshes = [];
    public readonly Dictionary<ulong, ulong> MeshTextures = [];  // mesh -> render texture
    public readonly Dictionary<ulong, FakeTerrain> Regions = [];
    public readonly HashSet<uint> GameHighlights = [];
    public readonly HashSet<uint> NoModel = [];
    public readonly HashSet<uint> OtherTools = [];  // highlight groups another tool uses (4 to 7)
    public uint Setting;  // 0 game-first, 1 mods-first, 2 off
    public ulong NextHandle = 1;
    public long Seq;
    public ulong Sets, Steps;
}

internal sealed unsafe class RenderFake : IKitFake
{
    public const string Service = RenderNative.Service;
    public const string OutlineRow = Ui.World.OutlineCapability;
    public const string CameraRow = "render.camera";
    public const uint Waiting = 0, Shown = 1, Game = 2, Ended = 3;
    public const uint Ok = 0, Pending = 1, Outshone = 2, NoModelReason = 3, SwitchedOff = 4, Removed = 16, Despawned = 17,
        World = 18, Expired = 19;
    public const int MaxPerOwner = 1024;

    private const string NoFrames = "the test kit draws no frames, so there is nothing to measure";
    private static RenderNative.TableV2* _table;

    string IKitFake.Service => Service;

    public void Register()
    {
        if (_table == null)
        {
            // the whole 1.0 table; what the kit does not answer stays null, and Kiln.Ui and Kiln.Visuals say so
            var v2 = (RenderNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(RenderNative.TableSecondViews));
            var t = &v2->Base;
            t->Header = new ServiceHeader { Size = (uint)sizeof(RenderNative.TableSecondViews), Version = 6 };  // other v7-v9 features remain absent
            t->GetStatus = &Status;
            t->AcquireFrames = &AcquireFrames;
            t->Release = &Release;
            t->GetCamera = &Camera;
            t->WorldToScreen = &WorldToScreen;
            t->Line = &Line;
            t->Rect = &Rect;
            t->Circle = &Circle;
            t->Triangle = &Triangle;
            t->Polyline = &Polyline;
            t->Text = &Text;
            t->TextSize = &TextSize;
            t->Image = &Image;
            v2->AddOutline = &AddOutline;
            v2->GetOutlineInfo = &OutlineInfo;
            v2->RemoveOutline = &RemoveOutline;
            v2->ClearOutlines = &ClearOutlines;
            v2->GetOutlineStatus = &OutlineStatus;
            RenderTextureFake.Fill((RenderNative.TableUploads*)v2);
            ((RenderNative.TableMeshes*)v2)->MeshDraw = &DrawMesh;
            ((RenderNative.TableMeshes*)v2)->MeshRead = &ReadMesh;
            ((RenderNative.TableMaterials*)v2)->MeshMaterial = &Material;
            ((RenderNative.TableTerrain*)v2)->TerrainWatch = &FakeTerrain.Watch;
            ((RenderNative.TableTerrain*)v2)->TerrainRead = &FakeTerrain.Read;
            var outlines = (RenderNative.TableOutlines*)v2;
            outlines->SetColor = &SetColor;
            outlines->GetColor = &GetColor;
            outlines->GetColors = &GetColors;
            outlines->GetCopy = &GetCopy;
            var pictures = (RenderNative.TablePictures*)v2;
            pictures->MeshTexture = &SetMeshTexture;
            pictures->MeshTextureRead = &ReadMeshTexture;
            pictures->WorkRead = &ReadWork;
            RenderViewFake.Fill((RenderNative.TableSecondViews*)v2);
            _table = v2;  // process lifetime
        }
        KitBackend.Instance.RegisterTable(Service, (nint)_table);
        FakeTables.Features([OutlineRow, Ui.World.OutlineColorsCapability, RenderTextureFake.Row, Render.MeshTextureCapability,
            Render.SecondViewCapability,
            FakeTerrain.Observer, FakeTerrain.Refresh]);
        FakeTables.Offline(CameraRow, "the game's camera is not modelled by the test kit's fake of kiln.render");
        FakeTables.Offline(Ui.World.LiveSilhouetteCapability, "the test kit draws no models");
        FakeTables.Offline(Render.FrameCostCapability, NoFrames);
    }

    public void Start(KilnHarness harness) { }

    // the next client step: kiln.render's stage applies what was asked since
    public void BeforeStep(KilnHarness harness, ulong step)
    {
        var st = KitFakes.State<RenderFakeState>(harness);
        lock (st.Lock)
        {
            st.Steps++;
            Decide(st, harness.VirtualMs);
        }
        var textures = KitFakes.State<RenderTextureFakeState>(harness);
        RenderTextureFake.Frame(textures);
        RenderViewFake.Frame(KitFakes.State<RenderViewFakeState>(harness), textures);
    }

    public void End(KilnHarness harness)
    {
        var st = KitFakes.State<RenderFakeState>(harness);
        lock (st.Lock)
        {
            st.Meshes.Clear();
            st.MeshTextures.Clear();
            st.Regions.Clear();
            foreach (var r in st.All)
                if (r.State != Ended) EndReq(r, World);
        }
        harness.RenderTextures.EndWorld();
    }

    public void AddCoverage(List<CoverageRow> rows)
    {
        rows.Add(new CoverageRow("Outlines in the world", CoverageKind.RecordingFake, [Service, OutlineRow],
            "Ui.World.Outline's own code on the kit's kiln.render: each request is recorded with its entity, colour, pulse, " +
            "priority, duration and ThroughWalls flag (KilnHarness.Outlines.All, Live, Of, Showing); at the start of the next step the native rules " +
            "decide its state: on one entity the highest priority, then the newest, shows and the others wait (Outshone); the " +
            "game's own highlight shows instead (GameHighlight) unless the player's setting is mods-first; off keeps every " +
            "request waiting; an entity without a model waits (HideModel); four colours at once, fewer while other tools use the " +
            "game's highlight groups (OtherTool), and one more shares the nearest (ColorShared); WorldOutline.SetColor recolours " +
            "a running one; a duration ends on the harness's virtual time. Despawn and EndWorld end requests, SetState pins one. " +
            "Offline: the game's highlight itself, RenderFrameEvent's drawing (the draw functions do nothing; Render.Available " +
            "is false without kiln.ui) and the camera (render.camera)."));
        rows.Add(RenderTextureFake.Coverage);
        rows.Add(RenderViewFake.Coverage);
        rows.Add(new CoverageRow("Terrain regions", CoverageKind.RecordingFake, [Service, FakeTerrain.Observer, FakeTerrain.Refresh],
            "Render.WatchTerrain records the box, capacity and refresh. KilnHarness.SupplyTerrainChunk copies a grid into matching watches. No game workers or actual remeshing."));
        rows.Add(new CoverageRow("Scene meshes", CoverageKind.RecordingFake, [Service, Render.MeshTextureCapability],
            "Render.DrawMesh records the owner and revision. The next step marks that revision drawn. SetTexture records the " +
            "texture, and ReadTexture answers Waiting until the test calls KilnHarness.RenderTextures.FinishWorldPicture. " +
            "Render.ReadFrameCost says that nothing is measured. No camera, pixels or GPU."));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawMesh(ulong owner, ulong id, RenderNative.Mesh* d, ulong* result)
    {
        try
        {
            if (State is not { } st || owner == 0 || d == null || result == null || d->Size < sizeof(RenderNative.Mesh))
                return FakeTables.InvalidArgument;
            if (d->Png != 0) DataImage.DecodePng(new ReadOnlySpan<byte>(d->Picture, checked((int)d->Bytes)));
            lock (st.Lock)
            {
                ulong revision = 1;
                var stage = d->Stage;
                var depth = d->Depth;
                var motion = d->Motion;
                var priority = d->Priority;
                if (id == 0) id = st.NextHandle++;
                else
                {
                    if (!st.Meshes.TryGetValue(id, out var old) || old.Owner != owner) return FakeTables.NotFound;
                    revision = old.Revision + 1;
                    if (d->Move != 0)
                        (stage, depth, motion, priority) = (old.Stage, old.Depth, old.Motion, old.Priority);
                }
                st.Meshes[id] = (owner, revision, st.Steps, stage, depth, motion, priority);
                *result = id;
                return FakeTables.Ok;
            }
        }
        catch { return FakeTables.InvalidArgument; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Material(ulong owner, ulong id, RenderNative.Material* m)
    {
        try
        {
            if (State is not { } st || m == null || m->Size < sizeof(RenderNative.Material))
                return FakeTables.InvalidArgument;
            lock (st.Lock)
            {
                if (!st.Meshes.TryGetValue(id, out var model) || model.Owner != owner) return FakeTables.NotFound;
                if (m->Kind != 0 && (model.Motion != 0 || model.Depth == 2 || (m->Kind == 1 && model.Depth == 0)))
                    return FakeTables.InvalidArgument;
                for (int i = 0; i < 4; ++i)
                    if (m->Fragment[i] == (uint)MeshRgbOp.DepthFade && model.Depth == 0) return FakeTables.InvalidArgument;
                model.Revision++;
                model.Submitted = st.Steps;
                st.Meshes[id] = model;
                return FakeTables.Ok;
            }
        }
        catch { return FakeTables.InvalidArgument; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadMesh(ulong owner, ulong id, RenderNative.MeshResult* result)
    {
        try
        {
            if (State is not { } st) return FakeTables.NotFound;
            lock (st.Lock)
            {
                if (!st.Meshes.TryGetValue(id, out var model) || model.Owner != owner) return FakeTables.NotFound;
                if (result == null) { st.Meshes.Remove(id); st.MeshTextures.Remove(id); return FakeTables.Ok; }
                if (result->Size < sizeof(RenderNative.MeshResult)) return FakeTables.InvalidArgument;
                result->Requested = model.Stage;
                result->Depth = model.Depth;
                result->MotionRequested = model.Motion;
                result->Priority = model.Priority;
                result->Generation = model.Revision;
                if (st.Steps > model.Submitted)
                {
                    result->Effective = model.Stage == 0 ? (uint)MeshStage.BeforeWater : model.Stage;
                    result->EffectiveDepth = model.Depth;
                    result->Frame = st.Steps;
                    result->Drawn = 1;
                }
                return FakeTables.Ok;
            }
        }
        catch { return FakeTables.NotFound; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetMeshTexture(ulong owner, ulong id, ulong texture, RenderNative.MeshTexture* o)
    {
        try
        {
            if (State is not { } st || o == null || o->Size < sizeof(RenderNative.MeshTexture)) return FakeTables.InvalidArgument;
            *o = new() { Size = (uint)sizeof(RenderNative.MeshTexture) };
            if (texture != 0 && FakeTables.Off(Render.MeshTextureCapability))
                return Refuse(o, FakeTables.Unavailable, $"{Render.MeshTextureCapability} is switched off by the test");
            var textures = FakeTables.Active(Service) is { } h ? KitFakes.State<RenderTextureFakeState>(h) : null;
            if (texture != 0)
            {
                if (textures == null) return FakeTables.NotFound;
                lock (textures.Lock)
                    if (RenderTextureFake.Find(textures, texture) is not { Live: true } t || t.Owner != owner)
                        return Refuse(o, FakeTables.NotFound, "This owner has no such texture.");
            }
            lock (st.Lock)
            {
                if (!st.Meshes.TryGetValue(id, out var model) || model.Owner != owner)
                    return Refuse(o, FakeTables.NotFound, "This owner has no such mesh.");
                if (texture == 0) st.MeshTextures.Remove(id);
                else st.MeshTextures[id] = texture;
                model.Revision++;
                model.Submitted = st.Steps;
                st.Meshes[id] = model;
            }
            Describe(o, texture, textures);
            return FakeTables.Ok;
        }
        catch { return FakeTables.InvalidArgument; }

        static int Refuse(RenderNative.MeshTexture* o, int rc, string why)
        {
            RenderTextureFake.Text(o->Detail, 128, why);
            return rc;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadMeshTexture(ulong owner, ulong id, RenderNative.MeshTexture* o)
    {
        try
        {
            if (o == null || o->Size < sizeof(RenderNative.MeshTexture)) return FakeTables.InvalidArgument;
            if (State is not { } st) return FakeTables.NotFound;
            ulong texture;
            lock (st.Lock)
            {
                if (!st.Meshes.TryGetValue(id, out var model) || model.Owner != owner) return FakeTables.NotFound;
                st.MeshTextures.TryGetValue(id, out texture);
            }
            *o = new() { Size = (uint)sizeof(RenderNative.MeshTexture) };
            Describe(o, texture, FakeTables.Active(Service) is { } h ? KitFakes.State<RenderTextureFakeState>(h) : null);
            return FakeTables.Ok;
        }
        catch { return FakeTables.NotFound; }
    }

    private static void Describe(RenderNative.MeshTexture* o, ulong texture, RenderTextureFakeState? textures)
    {
        o->Texture = texture;
        if (texture == 0 || textures == null) return;
        o->State = (uint)MeshTextureState.Waiting;
        lock (textures.Lock)
        {
            if (RenderTextureFake.Find(textures, texture)?.World is not { } p)
            {
                RenderTextureFake.Text(o->Detail, 128, "no picture of the world is finished yet (KilnHarness.RenderTextures.FinishWorldPicture)");
                return;
            }
            o->State = (uint)MeshTextureState.Shown;
            (o->Frame, o->Width, o->Height) = (p.Frame, p.Width, p.Height);
            if (p.View is { } view && p.Projection is { } projection)
                (o->HasCamera, o->View, o->Projection) = (1, view, projection);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadWork(ulong view, RenderNative.Work* w)
    {
        if (w == null || w->Size < sizeof(RenderNative.Work)) return FakeTables.InvalidArgument;
        *w = new() { Size = (uint)sizeof(RenderNative.Work), GpuNs = -1, ViewGpuNs = -1 };
        RenderTextureFake.Text(w->Detail, 128, NoFrames);
        return FakeTables.Unavailable;
    }

    internal static RenderFakeState? State =>
        FakeTables.Active(Service) is { } h ? KitFakes.State<RenderFakeState>(h) : null;

    internal static void EndReq(RenderFakeState.Req r, uint reason)
    {
        r.State = Ended;
        r.Reason = reason;
        r.Group = 0;
        r.Merged = 0;
    }

    /// <summary>kiln.render's stage over the live requests: durations, then per entity who shows, then the colour groups.</summary>
    internal static void Decide(RenderFakeState st, long nowMs)
    {
        foreach (var r in st.All)
            if (r.State != Ended && r.DurationMs != 0 && nowMs - r.MadeMs >= r.DurationMs)
                EndReq(r, Expired);
        var shown = new List<RenderFakeState.Req>();
        foreach (var group in st.All.Where(r => r.State != Ended && !r.Pinned).GroupBy(r => r.Entity))
        {
            var winner = group.OrderByDescending(r => r.Priority).ThenByDescending(r => r.Seq).First();
            foreach (var r in group)
            {
                r.Group = 0;
                r.Merged = 0;
                if (st.Setting == 2) (r.State, r.Reason) = (Waiting, SwitchedOff);
                else if (st.NoModel.Contains(r.Entity)) (r.State, r.Reason) = (Waiting, NoModelReason);
                else if (!ReferenceEquals(r, winner)) (r.State, r.Reason) = (Waiting, Outshone);
                else if (st.Setting == 0 && st.GameHighlights.Contains(r.Entity)) (r.State, r.Reason) = (Game, Ok);
                else
                {
                    (r.State, r.Reason) = (Shown, Ok);
                    shown.Add(r);
                }
            }
        }
        // a highlight group (4 to 7) per distinct (colour, pulse), those no other tool uses; a further pair shares the nearest's
        var groups = new List<uint>();
        for (var g = 4u; g <= 7; g++)
            if (!st.OtherTools.Contains(g)) groups.Add(g);
        var pairs = new List<(uint Rgba, uint Pulse, uint Group)>();
        foreach (var r in shown.OrderByDescending(r => r.Priority).ThenBy(r => r.Seq))
        {
            var pulse = r.Flags & RenderNative.OutlinePulse;
            var have = pairs.FindIndex(p => p.Rgba == r.Rgba && p.Pulse == pulse);
            if (have >= 0)
            {
                r.Group = pairs[have].Group;
                continue;
            }
            if (pairs.Count < groups.Count)
            {
                var g = groups[pairs.Count];
                pairs.Add((r.Rgba, pulse, g));
                r.Group = g;
                continue;
            }
            if (pairs.Count == 0)  // every group is another tool's: that tool's highlight shows
            {
                (r.State, r.Reason) = (Game, Ok);
                continue;
            }
            r.Group = pairs.OrderBy(p => Distance(p.Rgba, r.Rgba)).First().Group;
            r.Merged = 1;
        }
        foreach (var r in shown)
        {
            if (r.State != Shown) continue;
            var pair = pairs.First(p => p.Group == r.Group);
            r.ShownRgba = pair.Rgba;
            r.ShownPulse = pair.Pulse == 0 ? 0u : 1u;
        }
        st.Sets += (ulong)shown.Count;
    }

    private static int Distance(uint a, uint b)
    {
        int dr = (int)(a >> 24) - (int)(b >> 24), dg = (int)((a >> 16) & 0xFF) - (int)((b >> 16) & 0xFF),
            db = (int)((a >> 8) & 0xFF) - (int)((b >> 8) & 0xFF);
        return dr * dr + dg * dg + db * db;
    }

    // ---- frames and camera: not modelled ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Status(RenderNative.Status* s) => FakeTables.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AcquireFrames(ulong owner, ulong* h)
    {
        if (h != null) *h = 0;
        return FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Release(ulong h) => FakeTables.NotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Camera(RenderNative.Camera* c)
    {
        if (c != null && c->Size >= (uint)sizeof(RenderNative.Camera))
        {
            var size = c->Size;
            *c = default;
            c->Size = size;
        }
        return FakeTables.Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte WorldToScreen(double* world, float w, float h, float* o) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Line(float x0, float y0, float x1, float y1, uint rgba, float th) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Rect(float x0, float y0, float x1, float y1, uint rgba, float rounding, float th, int filled) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Circle(float x, float y, float r, uint rgba, int segments, float th, int filled) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Triangle(float x0, float y0, float x1, float y1, float x2, float y2, uint rgba, float th, int filled) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Polyline(float* xy, uint count, uint rgba, float th, int closed, int filled) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Text(float x, float y, uint rgba, float size, uint flags, NativeStr text) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(NativeStr text, float size, float* w, float* h)
    {
        if (w != null) *w = 0;
        if (h != null) *h = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Image(ulong image, float x0, float y0, float x1, float y1, float u0, float v0, float u1, float v1, uint tint) { }

    // ---- outlines ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AddOutline(ulong owner, uint entity, RenderNative.Outline* o, ulong* h)
    {
        try
        {
            if (h != null) *h = 0;
            if (owner == 0 || entity == 0 || o == null || h == null || o->Size < (uint)sizeof(RenderNative.Outline) ||
                (o->Rgba & 0xFF) == 0 || (o->Flags & ~(RenderNative.OutlinePulse | RenderNative.OutlineThroughWalls | RenderNative.OutlineCopy)) != 0 ||
                (o->Flags & (RenderNative.OutlineThroughWalls | RenderNative.OutlineCopy)) == RenderNative.OutlineCopy || o->Reserved != 0)
                return FakeTables.InvalidArgument;
            if (FakeTables.Off(OutlineRow) || KitBackend.Instance.Harness is not { } harness || State is not { } st)
                return FakeTables.Unavailable;
            lock (st.Lock)
            {
                if (st.All.Count(r => r.Owner == owner && r.State != Ended) >= MaxPerOwner) return FakeTables.BufferTooSmall;
                var r = new RenderFakeState.Req
                {
                    Handle = (0x52ul << 56) | st.NextHandle++, Owner = owner, Entity = entity, Rgba = o->Rgba, Flags = o->Flags,
                    DurationMs = o->DurationMs, Priority = o->Priority, Seq = ++st.Seq, MadeMs = harness.VirtualMs,
                };
                st.All.Add(r);
                *h = r.Handle;
            }
            return FakeTables.Ok;
        }
        catch
        {
            return FakeTables.Internal;
        }
    }

    private static RenderFakeState.Req? Find(RenderFakeState st, ulong handle) =>
        st.All.FirstOrDefault(r => r.Handle == handle && !r.Forgotten);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OutlineInfo(ulong handle, RenderNative.OutlineInfo* o)
    {
        // v3's position tail is optional: native outline_info still accepts the v2 24-byte prefix, and never writes a
        // partial position record. Unmodelled positions stay zero even when the caller's buffer contained old data.
        const uint oldSize = 24;
        if (o == null || o->Size < oldSize) return FakeTables.InvalidArgument;
        var size = o->Size >= (uint)sizeof(RenderNative.OutlineInfo) ? (uint)sizeof(RenderNative.OutlineInfo) : oldSize;
        RenderNative.OutlineInfo full = new() { Size = size };
        var rc = FakeTables.NotFound;
        if (State is { } st)
            lock (st.Lock)
            {
                if (Find(st, handle) is { } r)
                {
                    full.State = r.State;
                    full.Reason = r.Reason;
                    full.Entity = r.Entity;
                    full.Group = r.Group;
                    full.Merged = r.Merged;
                    rc = FakeTables.Ok;
                }
            }
        Buffer.MemoryCopy(&full, o, size, size);
        return rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RemoveOutline(ulong handle)
    {
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } r) return FakeTables.NotFound;
            if (r.State != Ended) EndReq(r, Removed);
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ClearOutlines(ulong owner)
    {
        if (owner == 0) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.Ok;
        lock (st.Lock)
            foreach (var r in st.All)
            {
                if (r.Owner != owner) continue;
                if (r.State != Ended) EndReq(r, Removed);
                r.Forgotten = true;  // outline_info answers NOT_FOUND from now on
            }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OutlineStatus(RenderNative.OutlineStatus* s)
    {
        if (s == null || s->Size < (uint)sizeof(RenderNative.OutlineStatus)) return FakeTables.InvalidArgument;
        var size = s->Size;
        *s = default;
        s->Size = size;
        var off = FakeTables.Off(OutlineRow);
        var st = State;
        s->Available = (byte)(off || st is null ? 0 : 1);
        var detail = off ? "ui.world_outline is switched off by the test" : st is null ? "no harness runs" : "";
        if (st is not null)
            lock (st.Lock)
            {
                var live = st.All.Where(r => r.State != Ended).ToArray();
                s->Installed = s->Staged = (byte)(live.Length > 0 ? 1 : 0);
                s->Setting = (byte)st.Setting;
                s->Requests = (uint)live.Length;
                s->Entities = (uint)live.Select(r => r.Entity).Distinct().Count();
                s->Shown = (uint)live.Where(r => r.State == Shown).Select(r => r.Entity).Distinct().Count();
                s->Game = (uint)live.Where(r => r.State == Game).Select(r => r.Entity).Distinct().Count();
                s->NoModel = (uint)live.Where(r => r.Reason == NoModelReason).Select(r => r.Entity).Distinct().Count();
                s->Sets = st.Sets;
                s->Steps = st.Steps;
            }
        var bytes = Encoding.UTF8.GetBytes(detail);
        for (var i = 0; i < bytes.Length && i < 159; i++) s->Detail[i] = bytes[i];
        return FakeTables.Ok;
    }

    // ---- outline colours and copies (1.0) ----
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetColor(ulong handle, uint rgba, uint pulse)
    {
        if ((rgba & 0xFF) == 0 || pulse > 1) return FakeTables.InvalidArgument;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } r || r.State == Ended) return FakeTables.NotFound;
            r.Rgba = rgba;
            r.Flags = (r.Flags & ~RenderNative.OutlinePulse) | (pulse != 0 ? RenderNative.OutlinePulse : 0);
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetColor(ulong handle, RenderNative.OutlineColor* c)
    {
        if (c == null || c->Size < (uint)sizeof(RenderNative.OutlineColor)) return FakeTables.InvalidArgument;
        *c = new RenderNative.OutlineColor { Size = (uint)sizeof(RenderNative.OutlineColor) };
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } r) return FakeTables.NotFound;
            c->Rgba = r.Rgba;
            c->Pulse = (r.Flags & RenderNative.OutlinePulse) != 0 ? 1u : 0u;
            if (r.State != Shown) return FakeTables.Ok;
            c->ShownRgba = r.Pinned ? r.Rgba : r.ShownRgba;
            c->ShownPulse = r.Pinned ? c->Pulse : r.ShownPulse;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetColors(RenderNative.OutlineColorCount* c)
    {
        if (c == null || c->Size < (uint)sizeof(RenderNative.OutlineColorCount)) return FakeTables.InvalidArgument;
        *c = default;
        c->Size = (uint)sizeof(RenderNative.OutlineColorCount);
        if (State is not { } st) return FakeTables.Ok;
        lock (st.Lock)
        {
            var shown = st.All.Where(r => r.State == Shown).ToArray();
            c->Taken = (uint)st.OtherTools.Count;
            c->Room = st.Setting == 2 ? 0 : 4 - c->Taken;
            c->Used = (uint)shown.Select(r => r.Group).Distinct().Count();
            c->Wanted = (uint)shown.Select(r => (r.Rgba, r.Flags & RenderNative.OutlinePulse)).Distinct().Count();
        }
        return FakeTables.Ok;
    }

    // No models here: a copy that was asked for reads as off, with the kit's reason.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetCopy(ulong handle, RenderNative.OutlineCopyState* c)
    {
        if (c == null || c->Size < (uint)sizeof(RenderNative.OutlineCopyState)) return FakeTables.InvalidArgument;
        *c = default;
        c->Size = (uint)sizeof(RenderNative.OutlineCopyState);
        var bytes = "the test kit draws no models"u8;
        for (var i = 0; i < bytes.Length; i++) c->Detail[i] = bytes[i];
        if (handle == 0) return FakeTables.Ok;
        if (State is not { } st) return FakeTables.NotFound;
        lock (st.Lock)
        {
            if (Find(st, handle) is not { } r) return FakeTables.NotFound;
            c->State = r.State == Shown && (r.Flags & RenderNative.OutlineCopy) != 0 ? RenderNative.CopyOff : RenderNative.CopyNone;
        }
        return FakeTables.Ok;
    }
}
