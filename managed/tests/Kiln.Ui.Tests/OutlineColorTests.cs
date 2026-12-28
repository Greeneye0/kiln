// SPDX-License-Identifier: MIT
// 1.0 (GitHub issue #454): WorldOutline.SetColor and ShownColor, Ui.World.OutlineColors, SilhouetteShape.Live and
// Ui.World.ShapeOutline against the fake kiln.render of WorldOutlineTests.cs. What the game does with them is
// native/services/ui/tests/outline_test.sh; the pictures are the client's.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.MeshSilhouetteTests;
using Xunit;

namespace WorldOutlineTestSuite;

public sealed unsafe partial class WorldOutlineTests
{
    private static readonly List<(ulong Handle, uint Rgba, uint Pulse)> Recoloured = [];
    private static uint _copyState, _shownRgba;
    private static readonly List<uint> LineColours = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeSetColor(ulong h, uint rgba, uint pulse)
    {
        if (!FakeRender.Infos.TryGetValue(h, out var e) || e.Info.State == RenderNative.OutlineEnded) return 2;
        Recoloured.Add((h, rgba, pulse));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetColor(ulong h, RenderNative.OutlineColor* c)
    {
        c->ShownRgba = _shownRgba;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetColors(RenderNative.OutlineColorCount* c)
    {
        (c->Room, c->Used, c->Wanted, c->Taken) = (3, 3, 5, 1);
        c->Detail[0] = (byte)'x';
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeGetCopy(ulong h, RenderNative.OutlineCopyState* c)
    {
        c->State = _copyState;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ColouredLine(float* xy, uint count, uint color, float width, int closed, int filled) => LineColours.Add(color);

    private static void InstallOutlineControls()
    {
        var t = (RenderNative.TableOutlines*)FakeRender.Table;
        FakeRender.Table->Base.Header.Size = (uint)sizeof(RenderNative.TableOutlines);
        t->SetColor = &FakeSetColor;
        t->GetColor = &FakeGetColor;
        t->GetColors = &FakeGetColors;
        t->GetCopy = &FakeGetCopy;
        Recoloured.Clear();
        LineColours.Clear();
        (_copyState, _shownRgba) = (0, 0);
    }

    [Fact]
    public void The_1_0_records_are_the_headers()
    {
        Assert.Equal((24, 184, 176, 600), (sizeof(RenderNative.OutlineColor), sizeof(RenderNative.OutlineColorCount),
            sizeof(RenderNative.OutlineCopyState), sizeof(RenderNative.TableOutlines)));
        Assert.Equal(568, (int)Marshal.OffsetOf<RenderNative.TableOutlines>(nameof(RenderNative.TableOutlines.SetColor)));
        Assert.Equal(592, (int)Marshal.OffsetOf<RenderNative.TableOutlines>(nameof(RenderNative.TableOutlines.GetCopy)));
        InstallOutlineControls();
        Assert.True(RenderNative.HasOutlineControls);
        foreach (var size in new uint[] { 568, 576, 584, 592, 599 })
        {
            FakeRender.Table->Base.Header.Size = size;
            Assert.False(RenderNative.HasOutlineControls);
            Assert.Null(RenderNative.ReadCopy(1));
        }
        FakeRender.Table->Base.Header.Size = 600;
        ((RenderNative.TableOutlines*)FakeRender.Table)->GetCopy = null;
        Assert.False(RenderNative.HasOutlineControls);
    }

    [Fact]
    public void SetColor_changes_the_running_request_and_ends_with_it()
    {
        InstallOutlineControls();
        var o = Ui.World.Outline(Chest, new OutlineOptions { Color = Color.Green, Pulse = true });
        Assert.Equal((Color.Green, true, (Color?)null), (o.Color, o.Pulse, o.ShownColor));
        Assert.True(o.SetColor(Color.Orange));                // the pulse stays
        Assert.True(o.SetColor(Color.Orange));                // the same again: nothing is sent
        Assert.True(o.SetColor(Color.Red, pulse: false));
        Assert.Equal([(o.Handle, Color.Orange.Rgba, 1u), (o.Handle, Color.Red.Rgba, 0u)], Recoloured);
        Assert.Equal((Color.Red, false, Color.Green), (o.Color, o.Pulse, o.Options.Color));
        Assert.Single(FakeRender.Added);                      // no second request
        Assert.Empty(FakeRender.Removed);
        _shownRgba = Color.Cyan.Rgba;
        Assert.Equal(Color.Cyan, o.ShownColor);
        Assert.Throws<ArgumentException>(() => o.SetColor(Color.Red.WithAlpha(0)));
        FakeRender.Set(o.Handle, RenderNative.OutlineEnded, 17);
        Assert.False(o.SetColor(Color.Red));                  // even if the colour is unchanged
        Assert.False(o.SetColor(Color.White));                // ended over there
        Assert.Equal(Color.Red, o.Color);
        o.Dispose();
        Assert.False(o.SetColor(Color.White));
        Assert.Null(o.ShownColor);
    }

    [Fact]
    public void An_older_core_keeps_the_colour_and_says_two()
    {
        using var o = Ui.World.Outline(Chest);
        Assert.False(o.SetColor(Color.Red));
        Assert.Equal((Ui.World.DefaultOutlineColor, (Color?)null), (o.Color, o.ShownColor));
        var c = Ui.World.OutlineColors;
        Assert.Equal((2, 0, 0), (c.Room, c.Used, c.TakenByOthers));
        Assert.Contains("older", c.Reason);
        InstallOutlineControls();
        Assert.Equal(new OutlineColors(3, 3, 5, 1, "x"), Ui.World.OutlineColors);
        Assert.Equal("", default(OutlineColors).Reason);  // never null, also for a value nobody filled
        Assert.Equal(default, new OutlineColors(0, 0, 0, 0, null!));
    }

    [Fact]
    public void The_silhouette_takes_the_new_colour()
    {
        PrepareSilhouettes([Ui.World.OutlineCapability, Ui.World.ThroughWallsCapability]);
        InstallOutlineControls();
        FakeRender.Table->Base.Polyline = &ColouredLine;
        using var o = Ui.World.Outline(Chest, new OutlineOptions { ThroughWalls = true, Color = Color.Green });
        Position(o.Handle, RenderNative.OutlineShown, 0);
        o.SetColor(Color.Red);
        DrawSilhouettes();
        Assert.Equal(3, LineColours.Count);
        Assert.All(LineColours, c => Assert.Equal(Color.Red.Rgba >> 8, c >> 8));
    }

    [Theory]
    [InlineData(RenderNative.CopyShown, SilhouetteShape.Live, SilhouetteReason.None, 0)]
    [InlineData(RenderNative.CopyWaiting, null, SilhouetteReason.NotInView, 0)]
    [InlineData(RenderNative.CopyDead, null, SilhouetteReason.CreatureDead, 0)]
    [InlineData(RenderNative.CopyNone, null, SilhouetteReason.OutlineNotShown, 0)]
    [InlineData(RenderNative.CopyNoRoom, SilhouetteShape.Box, SilhouetteReason.NoLiveRoom, 3)]
    [InlineData(RenderNative.CopyRefused, SilhouetteShape.Box, SilhouetteReason.LiveUnavailable, 3)]
    [InlineData(RenderNative.CopyOff, SilhouetteShape.Box, SilhouetteReason.LiveUnavailable, 3)]
    public void A_living_silhouette_is_the_games_copy_or_the_shape_that_stands_in(uint state, SilhouetteShape? shown,
        SilhouetteReason why, int lines)
    {
        PrepareSilhouettes([Ui.World.OutlineCapability, Ui.World.ThroughWallsCapability, Ui.World.LiveSilhouetteCapability]);
        InstallOutlineControls();
        using var o = Ui.World.Outline(Chest, new OutlineOptions { ThroughWalls = true, Silhouette = SilhouetteShape.Live });
        Assert.Equal(RenderNative.OutlineThroughWalls | RenderNative.OutlineCopy, FakeRender.Added[^1].Opts.Flags);
        Position(o.Handle, RenderNative.OutlineShown, 0);
        _copyState = state;
        DrawSilhouettes();
        Assert.Equal((shown, why, lines), (o.SilhouetteShown, o.SilhouetteReason, _silhouettePolylines));
    }

    [Fact]
    public void A_living_silhouette_needs_no_new_core_and_no_flag_without_through_walls()
    {
        PrepareSilhouettes([Ui.World.OutlineCapability, Ui.World.ThroughWallsCapability]);
        using var old = Ui.World.Outline(Chest, new OutlineOptions { ThroughWalls = true, Silhouette = SilhouetteShape.Live });
        Assert.Equal(RenderNative.OutlineThroughWalls, FakeRender.Added[^1].Opts.Flags);  // an older core would refuse the flag
        Position(old.Handle, RenderNative.OutlineShown, 0);
        DrawSilhouettes();
        Assert.Equal((SilhouetteShape.Box, SilhouetteReason.LiveUnavailable), (old.SilhouetteShown, old.SilhouetteReason));
        InstallOutlineControls();
        using var plain = Ui.World.Outline(Chest, new OutlineOptions { Silhouette = SilhouetteShape.Live });
        Assert.Equal(0u, FakeRender.Added[^1].Opts.Flags);
    }

    // ---- shapes of models that aren't drawn ----
    private static readonly Guid SomeModel = Guid.Parse("0f3f6f0a-6d1c-4b52-9a51-2f4f3a5f7a11");

    private static void DrawShapes() => typeof(ShapeOutlines).GetMethod("Draw", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1 } }]);

    // The row's own rule needs kiln.assets; here the models come from the test, so the test reports it.
    private static void WithShapes(Action test)
    {
        MeshShapes.ResetForTests();
        ShapeOutlines.ResetForTests();
        try
        {
            PrepareSilhouettes([Ui.World.OutlineCapability, "render.camera"]);
            InstallMeshTable();
            typeof(MeshShapes).GetField("_layout", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, MeshSilhouetteTests.L);
            UiCaps.Rows.Ensure();
            Assert.False(Ui.World.ShapeOutlinesAvailable);
            Capabilities.Report(Ui.World.ShapeOutlineCapability, CapabilityState.Available, CapabilityReason.None, "");
            var (head, blob) = MeshSilhouetteTests.Model();
            MeshShapes.ReadModel = id => id == SomeModel ? head : null;
            MeshShapes.ReadBlob = _ => blob;
            ShapeOutlines.World = () => 7;
            test();
        }
        finally
        {
            ShapeOutlines.ResetForTests();
            MeshShapes.ResetForTests();
        }
    }

    private static void WaitForModel() =>
        Assert.True(SpinWait.SpinUntil(() => MeshShapes.OfModel(SomeModel, out _) != null, 5000));

    [Fact]
    public void A_shape_is_read_once_drawn_moved_and_recoloured() => WithShapes(() =>
    {
        var s = Ui.World.ShapeOutline(GameModelRef.Model(SomeModel), new WorldPosition(0, 0, 10), new ShapeOutlineOptions { Color = Color.Green });
        Assert.Equal((ShapeOutlineState.Reading, true), (s.State, s.Active));
        DrawShapes();  // asks the worker
        WaitForModel();
        DrawShapes();
        Assert.Equal((ShapeOutlineState.Shown, 3), (s.State, _silhouettePolylines));
        Assert.True(s.MoveTo(new WorldPosition(0, 0, -10), scale: 2));
        DrawShapes();
        Assert.Equal((ShapeOutlineState.NotInView, 3), (s.State, _silhouettePolylines));  // behind the camera
        Assert.Equal((new WorldPosition(0, 0, -10), 2f), (s.Position, s.Scale));
        Assert.True(s.SetColor(Color.Red, pulse: true));
        Assert.Equal((Color.Red, true), (s.Color, s.Pulse));
        s.Dispose();
        s.Dispose();
        Assert.Equal((ShapeOutlineState.Removed, false, false), (s.State, s.Active, ShapeOutlines.Drawing));
        Assert.False(s.MoveTo(default));
        Assert.False(s.SetColor(Color.White));
        Assert.Null(MeshShapes.OfModel(SomeModel, out _));  // nothing shows it any more: the points went
    });

    [Fact]
    public void A_shape_of_an_unknown_model_and_a_switched_off_setting_say_so() => WithShapes(() =>
    {
        using var s = Ui.World.ShapeOutline(GameModelRef.Model(Guid.NewGuid()), new WorldPosition(0, 0, 10));
        Assert.True(SpinWait.SpinUntil(() => { DrawShapes(); return s.State == ShapeOutlineState.NoShape; }, 5000));
        FakeRender.Table->GetOutlineStatus = &SwitchedOff;
        DrawShapes();
        Assert.Equal(ShapeOutlineState.SwitchedOff, s.State);
        Capabilities.Report(Ui.World.ShapeOutlineCapability, CapabilityState.Unavailable, CapabilityReason.Policy, "off by the test");
        DrawShapes();
        Assert.Equal((ShapeOutlineState.Unavailable, 0), (s.State, _silhouettePolylines));
        var e = Assert.Throws<KilnUnavailableException>(() => Ui.World.ShapeOutline(GameModelRef.Model(SomeModel), default));
        Assert.Equal(Ui.World.ShapeOutlineCapability, e.Capability);
    });

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SwitchedOff(RenderNative.OutlineStatus* s)
    {
        s->Setting = 2;
        return 0;
    }

    [Fact]
    public void An_items_or_a_templates_model_is_looked_up_on_the_tick() => WithShapes(() =>
    {
        var asked = new List<GameModelRef>();
        (int, Guid) answer = (UiValuesNative.NotFound, default);
        ShapeOutlines.ModelOf = m => { asked.Add(m); return answer; };
        using var s = Ui.World.ShapeOutline(GameModelRef.Prop("Prop_Lantern_01"), new WorldPosition(0, 0, 10));
        Assert.Empty(asked);  // not in the mod's call
        ShapeOutlines.LookUp();
        Assert.Equal((GameModelRef.Prop("Prop_Lantern_01"), ShapeOutlineState.NoModel), (Assert.Single(asked), s.State));
        DrawShapes();
        Assert.Equal(ShapeOutlineState.NoModel, s.State);
        answer = (UiValuesNative.Ok, SomeModel);
        for (var i = 0; i < 60; i++) ShapeOutlines.LookUp();
        Assert.Equal(2, asked.Count);  // again after about a second, then never
        DrawShapes();
        WaitForModel();
        DrawShapes();
        Assert.Equal(ShapeOutlineState.Shown, s.State);
    });

    [Fact]
    public void Shapes_end_with_time_world_and_mod() => WithShapes(() =>
    {
        var model = GameModelRef.Model(SomeModel);
        var brief = Ui.World.ShapeOutline(model, default, new ShapeOutlineOptions { Duration = TimeSpan.FromMilliseconds(1) });
        Assert.True(SpinWait.SpinUntil(() => brief.State == ShapeOutlineState.Expired, 5000));
        var mod = NewMod(73);
        var theirs = As(mod, () => Ui.World.ShapeOutline(model, default));
        using var kilns = Ui.World.ShapeOutline(model, default);
        mod.Retire();
        Assert.Equal((ShapeOutlineState.ModUnloaded, ShapeOutlineState.Reading), (theirs.State, kilns.State));
        ShapeOutlines.World = () => 8;
        DrawShapes();
        Assert.Equal((ShapeOutlineState.WorldEnded, false), (kilns.State, ShapeOutlines.Drawing));
        ShapeOutlines.World = () => 0;
        Assert.Equal(ShapeOutlineState.WorldEnded, Ui.World.ShapeOutline(model, default).State);
        Assert.False(ShapeOutlines.Drawing);
    });

    [Fact]
    public void A_shape_cannot_be_moved_or_recoloured_after_its_world_ends_between_frames() => WithShapes(() =>
    {
        using var s = Ui.World.ShapeOutline(GameModelRef.Model(SomeModel), default);
        ShapeOutlines.World = () => 9;
        Assert.False(s.MoveTo(new WorldPosition(1, 2, 3)));
        Assert.False(s.SetColor(Color.Red));
        Assert.False(ShapeOutlines.Drawing);
        Assert.Equal(ShapeOutlineState.WorldEnded, s.State);
    });

    [Fact]
    public void Fresh_template_requests_do_not_repeat_every_failed_lookup() => WithShapes(() =>
    {
        var calls = 0;
        ShapeOutlines.ModelOf = _ => { calls++; return (UiValuesNative.NotFound, default); };
        for (var i = 0; i < 10; ++i)
        {
            Ui.World.ShapeOutline(GameModelRef.Prop("Missing_" + i), default);
            ShapeOutlines.LookUp();
        }
        Assert.Equal(10, calls);
        ShapeOutlines.World = () => 0;
        for (var i = 0; i < 60; ++i) ShapeOutlines.LookUp();
        Assert.Equal(10, calls);
        Assert.False(ShapeOutlines.Drawing);
    });

    [Fact]
    public void Oversized_model_heads_fail_before_a_blob_is_requested() => WithShapes(() =>
    {
        var (head, blob) = MeshSilhouetteTests.Model();
        Array.Resize(ref head, 65537);
        var blobs = 0;
        MeshShapes.ReadModel = _ => head;
        MeshShapes.ReadBlob = _ => { Interlocked.Increment(ref blobs); return blob; };
        using var shape = Ui.World.ShapeOutline(GameModelRef.Model(SomeModel), new WorldPosition(0, 0, 10));
        Assert.True(SpinWait.SpinUntil(() => { DrawShapes(); return shape.State != ShapeOutlineState.Reading; }, 5000));
        Assert.Equal(ShapeOutlineState.NoShape, shape.State);
        Assert.Equal(0, Volatile.Read(ref blobs));
    });

    [Fact]
    public void A_busy_worker_takes_eight_including_the_active_model_and_retries_the_ninth() => WithShapes(() =>
    {
        var ids = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();
        var (head, _) = MeshSilhouetteTests.Model();
        var reads = 0;
        using var busy = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        MeshShapes.ReadModel = _ =>
        {
            if (Interlocked.Increment(ref reads) == 1) { busy.Set(); resume.Wait(5000); }
            return head;
        };
        try
        {
            MeshShapes.OfModel(ids[0], out _);
            Assert.True(busy.Wait(5000));
            foreach (var id in ids)
            {
                Assert.Null(MeshShapes.OfModel(id, out var why));
                Assert.Equal(SilhouetteReason.ShapePending, why);
            }
        }
        finally { resume.Set(); }
        Assert.True(SpinWait.SpinUntil(() => MeshShapes.OfModel(ids[7], out _) != null, 5000));
        Assert.Equal(8, Volatile.Read(ref reads));
        Assert.True(SpinWait.SpinUntil(() => MeshShapes.OfModel(ids[8], out _) != null, 5000));
        Assert.Equal(9, Volatile.Read(ref reads));
    });

    [Fact]
    public void Retiring_a_model_read_does_not_start_a_blob_read_in_the_next_world() => WithShapes(() =>
    {
        var read = MeshShapes.ReadModel;
        var blob = MeshShapes.ReadBlob;
        var stale = 0;
        MeshShapes.ReadModel = id =>
        {
            if (id == SomeModel) MeshShapes.Clear();
            return read(SomeModel);
        };
        MeshShapes.ReadBlob = hash => { Interlocked.Increment(ref stale); return blob(hash); };
        Assert.Null(MeshShapes.OfModel(SomeModel, out _));
        var next = Guid.NewGuid();
        Assert.True(SpinWait.SpinUntil(() => MeshShapes.OfModel(next, out _) != null, 5000));
        Assert.Equal(1, Volatile.Read(ref stale));  // the next model only
    });

    [Fact]
    public void Late_calls_show_and_clear_nothing() => WithShapes(() =>
    {
        var model = GameModelRef.Model(SomeModel);
        using var kilns = Ui.World.ShapeOutline(model, default);
        var mod = NewMod(96);
        ShapeOutlineState State() => kilns.State;
        UiLateExact.ThrowsNothing(mod, () => Ui.World.ShapeOutline(model, default), State);
        UiLateExact.ThrowsNothing(mod, () => kilns.SetColor(Color.Red), () => kilns.Color);
        UiLateExact.ThrowsNothing(mod, () => kilns.MoveTo(new WorldPosition(1, 2, 3)), () => kilns.Position);
        using var mark = Ui.World.Outline(Chest);
        InstallOutlineControls();
        UiLateExact.ThrowsNothing(mod, () => mark.SetColor(Color.Red), () => mark.Color);
        UiLateExact.ThrowsNothing(mod, () => Ui.World.ClearShapeOutlines(), State);
        Assert.Equal(ShapeOutlineState.Reading, State());
    });

    [Fact]
    public void Shape_arguments_are_checked() => WithShapes(() =>
    {
        var model = GameModelRef.Model(SomeModel);
        Assert.Throws<ArgumentException>(() => Ui.World.ShapeOutline(GameModelRef.None, default));
        Assert.Throws<ArgumentException>(() => Ui.World.ShapeOutline(model, new WorldPosition(double.NaN, 0, 0)));
        Assert.Throws<ArgumentException>(() => Ui.World.ShapeOutline(model, default, new ShapeOutlineOptions { Color = Color.Red.WithAlpha(0) }));
        Assert.Throws<ArgumentException>(() => Ui.World.ShapeOutline(model, default, new ShapeOutlineOptions { Rotation = default }));
        foreach (var bad in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeOutlineOptions { Scale = bad });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeOutlineOptions { GlowIntensity = 1.5f });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeOutlineOptions { Duration = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ShapeOutlineOptions { Duration = TimeSpan.FromTicks(-1) });
        Assert.False(ShapeOutlines.Drawing);
    });
}
