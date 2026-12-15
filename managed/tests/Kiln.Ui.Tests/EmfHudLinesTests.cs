// SPDX-License-Identifier: MIT
// EMF's hud_set lines in Kiln's line boxes (EmfHudLines.cs, kiln-emf's private service "kiln.emf.hud"): the three places and their
// boxes, the order of a box (place then id, as the box orders by registration), updates in place, removals, a line that changes its
// place, the colour, the claim kiln-emf is given, a missing service, and the native table's marshalling. No game: a fake service,
// and a fake native table made of function pointers.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EmfHudLinesTests;

internal sealed class FakeHud : IEmfHudService
{
    public readonly List<EmfHudEntry> Lines = [];
    public uint Gen;
    public readonly List<bool> Claims = [];
    public int Reads;
    public bool Fail;

    public uint Generation => Gen;

    public bool TryRead(out uint generation, out IReadOnlyList<EmfHudEntry> lines)
    {
        Reads++;
        generation = Gen;
        // EMF's order: place, then the id's bytes
        lines = Lines.OrderBy(l => l.Place).ThenBy(l => l.Id, StringComparer.Ordinal).ToArray();
        return !Fail;
    }

    public void Claim(bool on) => Claims.Add(on);

    public void Set(string id, int place, string text, uint rgba = 0)
    {
        var at = Lines.FindIndex(l => l.Id == id);
        var line = new EmfHudEntry(id, place, rgba, text);
        if (at < 0) Lines.Add(line);
        else if (Lines[at] == line) return;
        else Lines[at] = line;
        Gen++;
    }

    public void Remove(string id)
    {
        if (Lines.RemoveAll(l => l.Id == id) > 0) Gen++;
    }
}

[Collection(UiSerial.Name)]
public sealed class EmfHudLinesTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeHud _svc = new();
    private long _now = 10_000;

    public EmfHudLinesTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        EmfHudLines.ResetForTests();
        EmfHudLines.Finder = () => _svc;
        EmfHudLines.Clock = () => _now;
    }

    public void Dispose()
    {
        EmfHudLines.ResetForTests();
        HudPanels.SyncLines([]);
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    // the ids of the lines the engine holds for an anchor, in the order the box draws them (without the prefix)
    private static string[] Box(HudAnchor anchor) =>
        UiEngine.HudLines().Where(l => l.Anchor == anchor && l.Id.StartsWith(EmfHudLines.Prefix)).Select(l => l.Id[EmfHudLines.Prefix.Length..]).ToArray();

    private static HudLine Line(string id) => Assert.IsType<HudLine>(UiEngine.FindHud(EmfHudLines.Prefix + id));

    [Fact]
    public void The_three_places_go_into_the_top_right_bottom_right_and_bottom_left_boxes()
    {
        _svc.Set("kills", 0, "Kills: 4");
        _svc.Set("skills", 1, "Skills");
        _svc.Set("blessing", 2, "Flame Blessing");
        EmfHudLines.Tick();
        Assert.Equal(["kills"], Box(HudAnchor.TopRight));
        Assert.Equal(["skills"], Box(HudAnchor.BottomRight));
        Assert.Equal(["blessing"], Box(HudAnchor.BottomLeft));
        Assert.Equal("Kills: 4", Line("kills").Text);
        Assert.All(UiEngine.HudLines(), l => Assert.True(l.PlayHudOnly));
        Assert.All(UiEngine.HudLines(), l => Assert.Null(l.Owner));
    }

    [Fact]
    public void The_ids_of_a_place_keep_EMF_order_after_adds_and_removals()
    {
        _svc.Set("b", 0, "b");
        _svc.Set("d", 0, "d");
        EmfHudLines.Tick();
        Assert.Equal(["b", "d"], Box(HudAnchor.TopRight));
        _svc.Set("e", 0, "e");  // after the last: only added
        _svc.Set("a", 0, "a");  // before the first: all registered again in order
        EmfHudLines.Tick();
        Assert.Equal(["a", "b", "d", "e"], Box(HudAnchor.TopRight));
        _svc.Set("c", 0, "c");  // in the middle
        EmfHudLines.Tick();
        Assert.Equal(["a", "b", "c", "d", "e"], Box(HudAnchor.TopRight));
        _svc.Remove("b");
        _svc.Remove("e");
        EmfHudLines.Tick();
        Assert.Equal(["a", "c", "d"], Box(HudAnchor.TopRight));
        _svc.Set("B", 0, "B");  // upper case sorts before lower case: the id's bytes
        _svc.Set("_x", 0, "_x");
        EmfHudLines.Tick();
        Assert.Equal(["B", "_x", "a", "c", "d"], Box(HudAnchor.TopRight));
        Assert.Equal(EmfHudLines.IdsOf(0), Box(HudAnchor.TopRight));
    }

    [Fact]
    public void A_line_that_stays_keeps_its_object_when_only_its_text_or_colour_changes()
    {
        _svc.Set("a", 0, "one");
        _svc.Set("b", 0, "two");
        EmfHudLines.Tick();
        var a = Line("a");
        var b = Line("b");
        _svc.Set("a", 0, "one more", 0x112233FF);
        EmfHudLines.Tick();
        Assert.Same(a, Line("a"));
        Assert.Same(b, Line("b"));
        Assert.Equal("one more", a.Text);
        Assert.Equal(new Color(0x11, 0x22, 0x33, 0xFF), a.Color);
        Assert.Equal(["a", "b"], Box(HudAnchor.TopRight));
        Assert.False(a.Disposed);
    }

    [Fact]
    public void A_colour_of_nothing_is_the_lines_default_and_the_alpha_is_kept()
    {
        _svc.Set("plain", 0, "x", 0);
        _svc.Set("faint", 0, "y", 0xFF8000_40);
        EmfHudLines.Tick();
        Assert.Equal(Color.White, Line("plain").Color);
        Assert.Equal(new Color(255, 128, 0, 0x40), Line("faint").Color);
        _svc.Set("faint", 0, "y", 0);  // back to no colour
        EmfHudLines.Tick();
        Assert.Equal(Color.White, Line("faint").Color);
    }

    [Fact]
    public void A_removed_line_is_disposed_and_the_last_one_empties_its_box()
    {
        _svc.Set("a", 1, "a");
        EmfHudLines.Tick();
        var a = Line("a");
        _svc.Remove("a");
        EmfHudLines.Tick();
        Assert.True(a.Disposed);
        Assert.Null(UiEngine.FindHud(EmfHudLines.Prefix + "a"));
        Assert.Empty(UiEngine.HudLines());
        Assert.Empty(EmfHudLines.IdsOf(1));
    }

    [Fact]
    public void A_line_that_changes_its_place_moves_to_the_other_box()
    {
        _svc.Set("a", 0, "a");
        _svc.Set("b", 0, "b");
        EmfHudLines.Tick();
        _svc.Set("a", 2, "a");
        EmfHudLines.Tick();
        Assert.Equal(["b"], Box(HudAnchor.TopRight));
        Assert.Equal(["a"], Box(HudAnchor.BottomLeft));
        Assert.Equal(2, UiEngine.HudLines().Count(l => l.Id.StartsWith(EmfHudLines.Prefix)));
    }

    [Fact]
    public void A_place_that_is_not_one_of_the_three_is_left_out()
    {
        _svc.Set("odd", 7, "x");
        _svc.Set("ok", 0, "y");
        EmfHudLines.Tick();
        Assert.Equal(["ok"], Box(HudAnchor.TopRight));
        Assert.Single(UiEngine.HudLines());
    }

    [Fact]
    public void Nothing_is_read_while_the_generation_stays_and_a_failed_read_is_asked_again()
    {
        _svc.Set("a", 0, "a");
        _svc.Fail = true;
        EmfHudLines.Tick();
        Assert.Equal(1, _svc.Reads);
        Assert.Empty(UiEngine.HudLines());  // nothing was read: nothing shown
        _svc.Fail = false;
        EmfHudLines.Tick();
        Assert.Equal(2, _svc.Reads);
        Assert.Equal(["a"], Box(HudAnchor.TopRight));
        EmfHudLines.Tick();
        EmfHudLines.Tick();
        Assert.Equal(2, _svc.Reads);  // the generation did not move
        _svc.Set("a", 0, "a2");
        EmfHudLines.Tick();
        Assert.Equal(3, _svc.Reads);
        Assert.Equal("a2", Line("a").Text);
    }

    [Fact]
    public void The_claim_is_held_from_the_first_tick_and_renewed_every_second()
    {
        EmfHudLines.Tick();
        Assert.Equal([true], _svc.Claims);  // even with no line yet: kiln-emf draws nothing from now on
        _now += EmfHudLines.ClaimEveryMs - 1;
        EmfHudLines.Tick();
        Assert.Single(_svc.Claims);
        _now += 1;
        EmfHudLines.Tick();
        Assert.Equal([true, true], _svc.Claims);
        _now -= 100_000;  // a clock that went back is a new start
        EmfHudLines.Tick();
        Assert.Equal(3, _svc.Claims.Count);
    }

    [Fact]
    public void A_missing_service_changes_nothing_and_throws_nothing()
    {
        EmfHudLines.Finder = () => null;
        EmfHudLines.Tick();
        EmfHudLines.Tick();
        Assert.Empty(UiEngine.HudLines());
        EmfHudLines.Finder = () => _svc;  // it appears later
        _svc.Set("a", 0, "a");
        EmfHudLines.Tick();
        Assert.Equal(["a"], Box(HudAnchor.TopRight));
    }

    [Fact]
    public void A_line_of_the_same_id_that_exists_is_taken_over_not_doubled()
    {
        using var other = UiEngine.AddHud(EmfHudLines.Prefix + "a", HudAnchor.BottomLeft);
        _svc.Set("a", 0, "from emf");
        EmfHudLines.Tick();
        Assert.Single(UiEngine.HudLines());
        Assert.Equal("from emf", other.Text);
        Assert.Equal(HudAnchor.TopRight, other.Anchor);
    }

    [Fact]
    public void Shutdown_hands_back_claim_removes_mirrored_lines_and_restarts_cleanly()
    {
        _svc.Set("kills", 0, "Kills: 4");
        _svc.Set("clock", 1, "14:05");
        EmfHudLines.Tick();
        var kills = Line("kills");
        Assert.Equal([true], _svc.Claims);
        Assert.Equal(["kills"], Box(HudAnchor.TopRight));
        Assert.Equal(["clock"], Box(HudAnchor.BottomRight));

        EmfHudLines.Shutdown();
        Assert.Equal([true, false], _svc.Claims);
        Assert.True(kills.Disposed);
        Assert.Empty(UiEngine.HudLines());
        Assert.Empty(EmfHudLines.IdsOf(0));
        Assert.Empty(EmfHudLines.IdsOf(1));

        // Second shutdown is a safe no-op (no duplicate claim(false)).
        EmfHudLines.Shutdown();
        Assert.Equal([true, false], _svc.Claims);

        // Clean restart after shutdown: re-syncs, re-claims, no duplicates, fresh handles.
        EmfHudLines.Tick();
        Assert.Equal([true, false, true], _svc.Claims);
        Assert.Equal(["kills"], Box(HudAnchor.TopRight));
        Assert.Equal(["clock"], Box(HudAnchor.BottomRight));
        Assert.NotSame(kills, Line("kills"));
        Assert.False(Line("kills").Disposed);
    }

    [Fact]
    public void Drawing_off_does_not_claim_and_releases_an_active_claim()
    {
        var drawing = false;
        EmfHudLines.DrawingEnabled = () => drawing;
        _svc.Set("a", 0, "a");
        EmfHudLines.Tick();
        Assert.Empty(_svc.Claims);
        Assert.Empty(UiEngine.HudLines());

        drawing = true;
        EmfHudLines.Tick();
        Assert.Equal([true], _svc.Claims);
        Assert.Equal(["a"], Box(HudAnchor.TopRight));

        drawing = false;
        EmfHudLines.Tick();
        Assert.Equal([true, false], _svc.Claims);
        Assert.Empty(UiEngine.HudLines());
    }

    [Fact]
    public void Failed_initial_read_does_not_claim_so_kiln_emf_keeps_drawing_fallback()
    {
        _svc.Set("a", 0, "a");
        _svc.Fail = true;
        EmfHudLines.Tick();
        Assert.Empty(_svc.Claims);
        Assert.Empty(UiEngine.HudLines());

        _svc.Fail = false;
        EmfHudLines.Tick();
        Assert.Equal([true], _svc.Claims);
        Assert.Equal(["a"], Box(HudAnchor.TopRight));
    }

    [Fact]
    public void Another_mods_line_is_never_hijacked_and_externally_disposed_handles_recover()
    {
        var dir = Directory.CreateTempSubdirectory("emf-hud-owner-").FullName;
        var mod = HostAccess.CreateContext(new ModInfo("other.mod", "Other", "1", dir), 33001, dir);
        try
        {
            HostAccess.Current = mod;
            var modLine = UiEngine.AddHud(EmfHudLines.Prefix + "owned", HudAnchor.BottomLeft);
            modLine.Text = "belongs to mod";
            HostAccess.Current = null;

            _svc.Set("owned", 0, "from emf");
            _svc.Set("mine", 0, "emf mine");
            EmfHudLines.Tick();

            // Other mod's line is untouched (text, anchor, owner preserved).
            Assert.Equal("belongs to mod", modLine.Text);
            Assert.Equal(HudAnchor.BottomLeft, modLine.Anchor);
            Assert.Same(mod, modLine.Owner);
            Assert.Equal(["mine"], Box(HudAnchor.TopRight));

            // Externally disposing a mirrored line leaves no stale handle on the next update.
            var firstMine = Line("mine");
            UiEngine.RemoveHud(firstMine);
            Assert.True(firstMine.Disposed);
            _svc.Set("mine", 0, "emf mine 2");
            EmfHudLines.Tick();
            var recreated = Line("mine");
            Assert.NotSame(firstMine, recreated);
            Assert.False(recreated.Disposed);
            Assert.Equal("emf mine 2", recreated.Text);

            UiEngine.RemoveHud(modLine);
        }
        finally
        {
            HostAccess.Current = null;
            mod.Retire();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Hud_editor_Apply_Cancel_and_Reset_work_with_mixed_Kiln_and_EMF_lines()
    {
        var prevConfig = KilnPaths.Config;
        var prevReady = UiEngine.HudReady;
        var dir = Directory.CreateTempSubdirectory("emf-hud-mixed-").FullName;
        var mod = HostAccess.CreateContext(new ModInfo("kiln.mod", "KilnMod", "1", dir), 33002, dir);
        try
        {
            UiEngine.HudReady = true;
            KilnPaths.Config = dir;
            HudLayouts.ResetForTests();
            HudLayouts.Debounce = TimeSpan.FromHours(1);
            HudLayouts.Load();

            // Register a Kiln mod HUD line and two EMF lines in the same TopRight box.
            HostAccess.Current = mod;
            var kilnLine = UiEngine.AddHud("kiln.mod.status", HudAnchor.TopRight);
            kilnLine.Text = "Kiln line";
            HostAccess.Current = null;

            _svc.Set("b", 0, "EMF B");
            _svc.Set("a", 0, "EMF A");
            EmfHudLines.Tick();

            var allTopRight = UiEngine.HudLines().Where(l => l.Anchor == HudAnchor.TopRight).Select(l => l.Id).ToArray();
            Assert.Equal(["kiln.mod.status", "emf:a", "emf:b"], allTopRight);

            HudPanels.SyncLines(UiEngine.HudLines());
            HudPanels.Plan(new UiViewport(1920, 1080, 1), 95001, false);
            var rect = new UiRect(1720, 80, 180, 60);
            HudPanels.LineDrawn(HudAnchor.TopRight, new HudBox(rect, rect, 1f, 1f));

            // 1. Cancel discards draft edits.
            using (var cancelLease = Assert.IsType<HudArrangement>(HudPanels.BeginForKiln()))
            {
                var snap = Assert.Single(Hud.Panels, p => p.LineGroup == HudAnchor.TopRight);
                Assert.True(cancelLease.Resize(snap, 1.4f));
                Assert.True(cancelLease.SetHidden(snap, true));
                Assert.Equal(1.4f, HudPanels.LineLayout(HudAnchor.TopRight)!.Value.Scale);
                Assert.True(cancelLease.Cancel());
            }
            Assert.Null(HudPanels.LineLayout(HudAnchor.TopRight));

            // 2. Apply saves layout while keeping mixed Kiln + EMF lines intact.
            var applied = new HudPanelLayout(HudAnchor.TopLeft, 300, 120, 1.25f, false);
            using (var applyLease = Assert.IsType<HudArrangement>(HudPanels.BeginForKiln()))
            {
                var snap = Assert.Single(Hud.Panels, p => p.LineGroup == HudAnchor.TopRight);
                Assert.True(applyLease.SetLayout(snap, applied));
                Assert.True(applyLease.Apply());
            }
            Assert.Equal(applied, HudPanels.LineLayout(HudAnchor.TopRight));
            Assert.Equal(applied, HudLayouts.Read(new HudPanelKey("@kiln", "hud-lines-TopRight")));
            Assert.Equal(["kiln.mod.status", "emf:a", "emf:b"],
                UiEngine.HudLines().Where(l => l.Anchor == HudAnchor.TopRight).Select(l => l.Id).ToArray());

            // 3. Reset restores defaults and clears saved override.
            using (var resetLease = Assert.IsType<HudArrangement>(HudPanels.BeginForKiln()))
            {
                var snap = Assert.Single(Hud.Panels, p => p.LineGroup == HudAnchor.TopRight);
                Assert.True(resetLease.Reset(snap));
                Assert.True(resetLease.Apply());
            }
            Assert.Null(HudPanels.LineLayout(HudAnchor.TopRight));
            Assert.Null(HudLayouts.Read(new HudPanelKey("@kiln", "hud-lines-TopRight")));

            UiEngine.RemoveHud(kilnLine);
        }
        finally
        {
            HostAccess.Current = null;
            mod.Retire();
            HudLayouts.ResetForTests();
            KilnPaths.Config = prevConfig == Path.Combine(KilnPaths.Root, "config") ? null! : prevConfig;
            UiEngine.HudReady = prevReady;
            Directory.Delete(dir, true);
        }
    }
}

public sealed unsafe class EmfHudNativeTests : IDisposable
{
    private static readonly List<EmfHudNative.Line> Lines = [];
    private static readonly List<uint> Claims = [];
    private static uint _generation;
    private static int _answer;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly EmfHudNative.Table* _table;

    private static EmfHudNative.Line Make(uint place, uint rgba, string id, string text)
    {
        var line = new EmfHudNative.Line { Place = place, Rgba = rgba };
        var i = Encoding.UTF8.GetBytes(id);
        var t = Encoding.UTF8.GetBytes(text);
        line.IdLen = (uint)i.Length;
        line.TextLen = (uint)t.Length;
        for (var k = 0; k < i.Length; k++) line.Id[k] = i[k];
        for (var k = 0; k < t.Length; k++) line.Text[k] = t[k];
        return line;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint NGeneration() => _generation;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NSnapshot(EmfHudNative.Line* output, uint capacity, uint* count, uint* generation)
    {
        *count = (uint)Lines.Count;
        if (generation != null) *generation = _generation;
        if (_answer != 0) return _answer;
        if (Lines.Count > capacity) return EmfHudNative.BufferTooSmall;
        for (var i = 0; i < Lines.Count; i++) output[i] = Lines[i];
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NClaim(uint on) => Claims.Add(on);

    public EmfHudNativeTests()
    {
        Lines.Clear();
        Claims.Clear();
        _generation = 3;
        _answer = 0;
        FakeUiTable.Install();
        _table = (EmfHudNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(EmfHudNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(EmfHudNative.Table), Version = 1 };
        _table->Generation = &NGeneration;
        _table->Snapshot = &NSnapshot;
        _table->Claim = &NClaim;
        EmfHudNative.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        EmfHudNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
    }

    [Fact]
    public void The_line_is_the_size_hud_service_h_says()
    {
        Assert.Equal(224, sizeof(EmfHudNative.Line));
    }

    [Fact]
    public void A_table_is_used_only_when_it_is_whole_and_of_a_version_this_understands()
    {
        Assert.NotNull(EmfHudNative.Of(_table));
        Assert.Null(EmfHudNative.Of(null));
        _table->Header.Size -= 1;
        Assert.Null(EmfHudNative.Of(_table));
        _table->Header.Size += 1;
        _table->Header.Version = 0;
        Assert.Null(EmfHudNative.Of(_table));
        _table->Header.Version = 1;
        _table->Header.Size = (uint)sizeof(EmfHudNative.Table) + 16;
        Assert.NotNull(EmfHudNative.Of(_table));
        _table->Header.Size = (uint)sizeof(EmfHudNative.Table);
        var claim = _table->Claim;
        _table->Claim = null;
        Assert.Null(EmfHudNative.Of(_table));
        _table->Claim = claim;
    }

    [Fact]
    public void Lines_come_over_with_their_text_in_UTF8_and_the_claim_is_a_number()
    {
        Lines.Add(Make(0, 0xFF0000FF, "kills", "Kills: 4 é 日本"));
        Lines.Add(Make(2, 0, "blessing", ""));
        var svc = EmfHudNative.Of(_table)!;
        Assert.Equal(3u, svc.Generation);
        Assert.True(svc.TryRead(out var gen, out var lines));
        Assert.Equal(3u, gen);
        Assert.Equal([new EmfHudEntry("kills", 0, 0xFF0000FF, "Kills: 4 é 日本"), new EmfHudEntry("blessing", 2, 0, "")], lines);
        svc.Claim(true);
        svc.Claim(false);
        Assert.Equal([1u, 0u], Claims);
    }

    [Fact]
    public void A_refusal_or_a_line_the_table_has_wrong_is_no_crash()
    {
        var svc = EmfHudNative.Of(_table)!;
        Lines.Add(Make(0, 0, "ok", "x"));
        var bad = Make(0, 0, "bad", "y");
        bad.IdLen = 200;  // past the field
        Lines.Add(bad);
        Assert.True(svc.TryRead(out _, out var lines));
        Assert.Equal(["ok"], lines.Select(l => l.Id));
        _answer = 5;
        Assert.False(svc.TryRead(out _, out lines));
        Assert.Empty(lines);
    }

    [Fact]
    public void Find_takes_the_table_from_the_backend_and_remembers_it()
    {
        Backend.Current = new FakeUiTable.Backend();
        Assert.Null(EmfHudNative.Find());
        EmfHudNative.ResetForTests();
        FakeUiTable.Other["kiln.emf.hud"] = (nint)_table;
        var first = EmfHudNative.Find();
        Assert.NotNull(first);
        Assert.Same(first, EmfHudNative.Find());
        FakeUiTable.Other.Remove("kiln.emf.hud");
        Assert.Same(first, EmfHudNative.Find());
    }

    [Fact]
    public void A_miss_is_not_asked_again_every_tick()
    {
        Backend.Current = new FakeUiTable.Backend();
        Assert.Null(EmfHudNative.Find());
        FakeUiTable.Other["kiln.emf.hud"] = (nint)_table;
        Assert.Null(EmfHudNative.Find());
        FakeUiTable.Other.Remove("kiln.emf.hud");
    }
}
