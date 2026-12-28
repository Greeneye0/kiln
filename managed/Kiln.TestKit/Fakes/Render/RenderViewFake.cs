// SPDX-License-Identifier: MIT
// kiln.render's second views of the world under the kit (kiln_render.h view_set and view_read, 1.0): Kiln.Ui's RenderView runs
// on them. The kit draws no world. A view is live from the step after the test says there is room for one
// (KilnHarness.RenderTextures.ViewRoom), and every n-th step counts as a drawing, unless it is hidden.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

internal sealed class RenderViewFakeState
{
    public sealed class View
    {
        public ulong Handle, Owner, Drawings, DrawnAt;
        public RenderNative.View Wish, Drawn;
        public uint State, Reason, Made;
        public string Detail = "";
    }

    public readonly object Lock = new();
    public readonly List<View> All = [];
    public ulong NextHandle = 1, Steps;
}

internal static unsafe class RenderViewFake
{
    public static void Fill(RenderNative.TableSecondViews* t)
    {
        t->ViewSet = &Set;
        t->ViewRead = &Read;
    }

    public static CoverageRow Coverage => new("Second views of the world", CoverageKind.RecordingFake, [RenderFake.Service, Render.SecondViewCapability],
        "Kiln.Ui's own RenderView on the kit's kiln.render: each view a mod makes is recorded with its place, lens, rate and quality " +
        "(KilnHarness.RenderTextures.Views). It waits until the test sets a ViewRoom that is Ready, is live from the next step, and " +
        "every n-th step then counts as a drawing unless the view is hidden. Offline: the picture, and every time it costs.");

    /// <summary>The game's next frame: what has room is live, and draws when it is its turn.</summary>
    public static void Frame(RenderViewFakeState st, RenderTextureFakeState textures)
    {
        ViewRoom room;
        lock (textures.Lock) room = textures.Room;
        lock (st.Lock)
        {
            st.Steps++;
            st.All.RemoveAll(v => !TextureLives(textures, v.Wish.Texture));
            foreach (var v in st.All)
            {
                if (room.State != ViewRoomState.Ready)
                {
                    v.State = (uint)RenderViewState.Waiting;
                    v.Reason = (uint)(room.State == ViewRoomState.None ? ViewRoomReason.NeedsRestart : room.Reason);
                    v.Detail = room.Detail.Length > 0 ? room.Detail : "no room for a second view (KilnHarness.RenderTextures.ViewRoom)";
                    continue;
                }
                if (v.State != (uint)RenderViewState.Live) v.Made++;
                (v.State, v.Reason, v.Detail) = ((uint)RenderViewState.Live, 0, "");
                if ((v.Wish.Flags & RenderNative.ViewHidden) != 0 || (v.Drawings != 0 && st.Steps - v.DrawnAt < v.Wish.Every)) continue;
                (v.Drawn, v.DrawnAt) = (v.Wish, st.Steps);
                v.Drawings++;
            }
        }
    }

    private static bool TextureLives(RenderTextureFakeState textures, ulong handle)
    {
        lock (textures.Lock) return RenderTextureFake.Find(textures, handle) is { Live: true };
    }

    private static (RenderViewFakeState Views, RenderTextureFakeState Textures)? State => FakeTables.Active(RenderFake.Service) is { } h
        ? (KitFakes.State<RenderViewFakeState>(h), KitFakes.State<RenderTextureFakeState>(h)) : null;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Set(ulong owner, ulong handle, RenderNative.View* v, ulong* result)
    {
        try
        {
            if (result != null) *result = 0;
            const int original = 232;
            if (owner == 0 || v == null || result == null || v->Size < original) return FakeTables.InvalidArgument;
            if (State is not { } st || FakeTables.Off(Render.SecondViewCapability)) return FakeTables.Unavailable;
            if (!TextureLives(st.Textures, v->Texture)) return FakeTables.NotFound;
            lock (st.Views.Lock)
            {
                var view = st.Views.All.Find(x => x.Handle == handle && x.Owner == owner);
                if (handle != 0 && view == null) return FakeTables.NotFound;
                if (view == null)
                {
                    view = new() { Handle = st.Views.NextHandle++, Owner = owner, Reason = (uint)ViewRoomReason.NoWorld, Detail = "waiting for a world" };
                    st.Views.All.Add(view);
                }
                RenderNative.View wish = default;
                Buffer.MemoryCopy(v, &wish, sizeof(RenderNative.View), v->Size >= sizeof(RenderNative.View) ? sizeof(RenderNative.View) : original);
                view.Wish = wish;
                *result = view.Handle;
            }
            return FakeTables.Ok;
        }
        catch { return FakeTables.Internal; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(ulong owner, ulong handle, RenderNative.ViewState* o)
    {
        try
        {
            const int original = 360;
            if (o != null && o->Size < original) return FakeTables.InvalidArgument;
            if (State is not { } st) return FakeTables.NotFound;
            lock (st.Views.Lock)
            {
                if (st.Views.All.Find(x => x.Handle == handle && x.Owner == owner) is not { } v) return FakeTables.NotFound;
                if (o == null) return st.Views.All.Remove(v) ? FakeTables.Ok : FakeTables.NotFound;
                var d = v.Drawn;
                RenderNative.ViewState state = new()
                {
                    Size = o->Size, State = v.State, Reason = v.Reason, Flags = v.Wish.Flags, Texture = v.Wish.Texture,
                    ContentFrame = v.DrawnAt,
                    Drawn = v.Drawings, Age = v.Drawings == 0 ? ulong.MaxValue : st.Views.Steps - v.DrawnAt, Every = v.Wish.Every,
                    Scale = v.Wish.Scale, Fov = d.Fov, NearPlane = d.NearPlane, FarPlane = d.FarPlane, DrawingMs = -1, AverageMs = -1,
                    Features = v.Made == 0 ? 0 : v.Wish.Features, Made = v.Made,
                };
                if ((d.Omit & 1) != 0) state.Objects.Reasons = state.Plants.Reasons = (uint)RenderViewOmission.Disabled;
                if ((d.Omit & 2) != 0) state.Actors.Reasons = (uint)RenderViewOmission.Disabled;
                Buffer.MemoryCopy(&state, o, o->Size, o->Size >= sizeof(RenderNative.ViewState) ? sizeof(RenderNative.ViewState) : original);
                for (var i = 0; i < 3; i++) o->Position[i] = d.Position[i];
                for (var i = 0; i < 4; i++) o->Rotation[i] = d.Rotation[i];
                RenderTextureFake.Text(o->Detail, 200, v.Detail);
                lock (st.Textures.Lock)
                    if (RenderTextureFake.Find(st.Textures, v.Wish.Texture) is { } t)
                    {
                        (o->Width, o->Height, o->Aspect) = (t.Width, t.Height, (float)t.Width / t.Height);
                        if (v.Drawings != 0) (o->UsedWidth, o->UsedHeight) = ((uint)(t.Width * d.Scale), (uint)(t.Height * d.Scale));
                    }
                return FakeTables.Ok;
            }
        }
        catch { return FakeTables.Internal; }
    }
}
