// SPDX-License-Identifier: MIT
// UiWindow.Title (settable) and TitleNote (0.2.0-dev.33.2, GitHub issue 270; hardened in 0.2.0-dev.33.3 from the
// dev33/api-interface review): the next frame begins the window with the new title and the same "###" id (its place, size,
// dock and remembered placement stay), the same title changes nothing, a null title is refused, "##", a trailing '#' or a NUL
// in a title or a note never reach the id, a removed window, a hidden window shown later, and a frame never sees a new title
// with an old key or note while other threads change both. A fake kiln.ui table records each Begin's name.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.UiPlacementTests;

[Collection(UiSerial.Name)]
public sealed unsafe class WindowRetitleTests : IDisposable
{
    private static readonly List<string> Begun = [];

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-retitle-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _made = [];
    private readonly FakeUiTable.Backend _backend = new();
    private readonly ModContext _mod;

    public WindowRetitleTests()
    {
        FakeUiTable.Install();
        ref var t = ref FakeUiTable.Table->Base.Base.Base;
        t.Begin = &Begin;
        t.WindowRect = &GetRect;
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        _mod = HostAccess.CreateContext(new ModInfo("perennial", "Perennial Crops", "1.7.0", _root), 0, _root);
        UiEngine.DrawContext.Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1 };
        Begun.Clear();
    }

    public void Dispose()
    {
        foreach (var d in _made) d.Dispose();
        UiPlacements.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr title, byte* open, uint flags)
    {
        Begun.Add(title.ToString());
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetRect(float* x, float* y, float* w, float* h)
    {
        *x = 100;
        *y = 100;
        *w = 400;
        *h = 300;
    }

    private UiWindow Window(string title = "Perennial Crops", UiWindowOptions? o = null)
    {
        var w = UiEngine.AddWindow(new UiWindow(title, _ => { }, o ?? new UiWindowOptions(), _mod));
        _made.Add(w);
        return w;
    }

    private static string Frame(UiWindow w)
    {
        Begun.Clear();
        UiEngine.DrawWindow(UiEngine.DrawContext, w);
        return Assert.Single(Begun);
    }

    // ImHashStr consumes each triple and stops at the first NUL. A backwards search misses overlapping delimiters.
    private static string IdOf(string name)
    {
        var end = name.IndexOf('\0');
        if (end >= 0) name = name[..end];
        var start = 0;
        for (int i = 0; (i = name.IndexOf("###", i, StringComparison.Ordinal)) >= 0; i += 3) start = i;
        return name[start..];
    }

    [Fact]
    public void The_next_frame_has_the_new_title_and_the_same_id()
    {
        var w = Window();
        var first = Frame(w);
        Assert.StartsWith("Perennial Crops###kiln.w", first);
        w.Title = "Perennial Crops - Restart Needed";
        Assert.Equal("Perennial Crops - Restart Needed", w.Title);
        var next = Frame(w);
        Assert.Equal("Perennial Crops - Restart Needed" + IdOf(first), next);
        Assert.Equal(IdOf(first), IdOf(next));
    }

    [Fact]
    public void The_same_title_again_changes_nothing()
    {
        var w = Window();
        var before = w.Titles;
        w.Title = "Perennial Crops";
        Assert.Same(before, w.Titles);
    }

    [Fact]
    public void A_null_title_is_refused()
    {
        var w = Window();
        Assert.Throws<ArgumentNullException>(() => w.Title = null!);
        Assert.Equal("Perennial Crops", w.Title);
    }

    [Fact]
    public void Id_delimiters_in_a_title_never_move_the_window_to_another_id()
    {
        var w = Window("Ledger");
        var id = IdOf(Frame(w));
        foreach (var t in new[] { "Ledger##hidden", "Ledger###other", "##", "###", "A ### B ## C" })
        {
            w.Title = t;
            Assert.Equal(id, IdOf(Frame(w)));
        }
    }

    [Theory]
    [InlineData("Count#")]
    [InlineData("Count##")]
    [InlineData("Item\0A")]
    public void A_title_or_note_cannot_consume_the_window_id(string text)
    {
        var w = Window();
        var id = IdOf(Frame(w));
        w.Title = text;
        Assert.Equal(id, IdOf(Frame(w)));
        w.TitleNote = text;
        Assert.Equal(id, IdOf(Frame(w)));
        Assert.Equal(text, w.TitleNote);
        w.TitleNote = "### #### %s";
        Assert.Equal("# # # # # # # %s", w.Titles.Caption.Split(" · ")[^1]);
    }

    [Fact]
    public void The_remembered_placement_and_dock_key_stay_with_the_original_title()
    {
        var w = Window(o: new UiWindowOptions { RememberPlacement = true, AcceptDock = true });
        Frame(w);
        w.Title = "Perennial Crops (2)";
        Frame(w);
        Assert.Equal("Perennial Crops", w.Placer.Id);
        Assert.Equal("Perennial Crops", w.DockKey);
        Assert.NotNull(UiPlacements.Get("perennial", window: true, "Perennial Crops"));
        Assert.Null(UiPlacements.Get("perennial", window: true, "Perennial Crops (2)"));
        Assert.Equal(new SavedWindowPlacement(300f / 1920, 250f / 1080, 0.5f, 0.5f, 400, 300), w.RememberedPlacement);
    }

    [Fact]
    public void A_note_follows_the_title_outside_the_id_and_is_text_not_an_id()
    {
        var w = Window("Perennial Crops##crops");
        var id = IdOf(Frame(w));
        w.TitleNote = "Restart needed";
        Assert.Equal("Perennial Crops · Restart needed" + id, Frame(w));
        Assert.Equal("Perennial Crops · Restart needed", w.Titles.Caption);
        Assert.Equal("Perennial Crops##crops", w.Title);
        w.TitleNote = "50% ## %s {0}";  // shown as written: never a format, never an id
        Assert.Equal("Perennial Crops · 50% # # %s {0}" + id, Frame(w));
        w.TitleNote = "";
        Assert.Null(w.TitleNote);
        Assert.Equal("Perennial Crops##crops" + id, Frame(w));
        w.TitleNote = null;
        Assert.Equal("Perennial Crops##crops" + id, Frame(w));
    }

    private static (string Name, string Caption, uint Flags, string Note) _chrome;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ChromeBegin(NativeStr name, ChromeNative.Window* w)
    {
        _chrome = (name.ToString(), w->Caption.ToString(), w->Flags, w->Note.ToString());
        return ChromeNative.Visible;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ChromeEnd() { }

    [Fact]
    public void Chrome_receives_the_title_and_a_separate_note_in_the_same_frame()
    {
        ChromeNative.Table table = default;
        table.Header = new ServiceHeader { Size = (uint)sizeof(ChromeNative.Table), Version = 1 };
        table.Begin = &ChromeBegin;
        table.End = &ChromeEnd;
        FakeUiTable.Other[ChromeNative.Service] = (nint)(&table);
        UiWindowChrome.ResetForTests();
        try
        {
            using var w = new UiWindow("Item", _ => { }, new UiWindowOptions { Style = UiStyle.Game }, null);
            UiEngine.DrawWindow(UiEngine.DrawContext, w);
            var original = _chrome;
            Assert.Equal("Item", original.Caption);
            w.Title = "Épée";
            UiEngine.DrawWindow(UiEngine.DrawContext, w);
            Assert.Equal((original.Name, "Épée", original.Flags, ""), _chrome);
            w.TitleNote = "50% ✓";
            UiEngine.DrawWindow(UiEngine.DrawContext, w);
            Assert.Equal((original.Name, "Épée", original.Flags, "50% ✓"), _chrome);
        }
        finally
        {
            FakeUiTable.Other.Remove(ChromeNative.Service);
            UiWindowChrome.ResetForTests();
        }
    }

    [Fact]
    public void A_retitle_keeps_the_note_and_a_note_keeps_the_title()
    {
        var w = Window();
        w.TitleNote = "3 waiting";
        w.Title = "Crops";
        Assert.Equal("3 waiting", w.TitleNote);
        w.TitleNote = "4 waiting";
        Assert.Equal("Crops", w.Title);
        Assert.StartsWith("Crops · 4 waiting###kiln.w", Frame(w));
    }

    [Fact]
    public void A_hidden_window_shows_the_last_title_when_it_opens()
    {
        var w = Window(o: new UiWindowOptions { StartOpen = false });
        w.Title = "Later";
        w.TitleNote = "new";
        w.Show();
        Assert.StartsWith("Later · new###kiln.w", Frame(w));
    }

    [Fact]
    public void A_removed_window_keeps_a_new_title_as_in_33_2()
    {
        // 0.2.0-dev.33.2 shipped the setters without a disposed check: the value is kept, nothing draws it.
        var w = Window();
        w.Dispose();
        w.Title = "Gone";
        w.TitleNote = "late";
        Assert.Equal("Gone", w.Title);
        Assert.Equal("late", w.TitleNote);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Removing_a_window_or_unloading_its_owner_retires_only_that_handle(bool unload)
    {
        var options = new UiWindowOptions { RememberPlacement = true, AcceptDock = true };
        var first = Window("Chest", options);
        var other = HostAccess.CreateContext(new ModInfo("second", "Second", "1.0.0", _root), 0, _root);
        using var second = UiEngine.AddWindow(new UiWindow("Chest", _ => { }, options, other));
        Assert.NotEqual(IdOf(Frame(first)), IdOf(Frame(second)));
        first.TitleNote = "Saved";
        var saved = first.RememberedPlacement;
        Assert.NotNull(saved);
        second.Placer.Drawn(new UiViewport(1920, 1080, 1), 600, 500, 400, 300, true);
        Assert.NotEqual(saved, second.RememberedPlacement);

        if (unload) UiEngine.Retire(_mod);
        else first.Dispose();
        first.TitleNote = "Late";
        first.Title = "Late";
        Assert.Null(first.RememberedPlacement);
        Assert.Equal("Late", first.TitleNote);  // kept, as 0.2.0-dev.33.2's setters keep it; a retired window is never drawn
        Assert.Equal("Late", first.Title);
        Assert.Null(UiEngine.FindDockable("perennial", "Chest"));
        Assert.Same(second, UiEngine.FindDockable("second", "Chest"));
        second.Title = "Coffre";
        Assert.StartsWith("Coffre###", Frame(second));
    }

    [Fact]
    public void A_frame_never_sees_a_mix_and_no_change_is_lost_while_threads_race()
    {
        var w = Window();
        var id = IdOf(w.Key);
        // Start a real fake-table frame alongside both writers in every round. A queued reader that
        // never got scheduled before cancellation used to pass this test with zero observations.
        using var start = new Barrier(3);
        const int rounds = 100, perRound = 200;
        void Sync()
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }
        Task Writer(Action<int> change) => Task.Factory.StartNew(() =>
        {
            for (var round = 0; round < rounds; ++round)
            {
                Sync();
                for (var i = 0; i < perRound; ++i) change(round * perRound + i);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var titles = Writer(i => w.Title = "Title " + i);
        var notes = Writer(i => w.TitleNote = "Note " + i);
        var bad = 0;
        for (var round = 0; round < rounds; ++round)
        {
            Sync();
            var s = w.Titles;
            var shown = s.Note is null ? s.Title : s.Title + " · " + s.Note;
            if (s.Key != shown + id || s.Caption != shown || IdOf(Frame(w)) != id) ++bad;
        }
        Task.WaitAll(titles, notes);
        Assert.Equal(0, bad);
        Assert.Equal("Title 19999", w.Title);  // neither thread's last change was lost to the other's
        Assert.Equal("Note 19999", w.TitleNote);
    }
}
