// SPDX-License-Identifier: MIT
// Which body shape the figure in the game's character preview has (0.2.0-dev.33.42): the staged draft's, a mod's, the character's own; and
// that native hears nothing as long as none is needed.
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CharacterEditorShapeTests : IDisposable
{
    private static readonly BodyShape Tall = BodyShape.Uniform(1.2f), Small = BodyShape.Uniform(0.8f);
    private readonly CharacterEditorTests.FakeEditorHost _host = new() { LocalPlayer = new(10), ClientWorldSession = 1 };
    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new() { IsClient = true };
    private ulong _owner = 101;

    public CharacterEditorShapeTests()
    {
        CharacterEditorRuntime.ResetForTests(_host);
        CharacterEditorRuntime.CallerOwnerOverride = () => _owner;
        VisualsRuntime.Reset(_visuals);
        VisualsRuntime.CallerOwnerOverride = () => _owner;
    }

    public void Dispose()
    {
        CharacterEditorRuntime.ResetForTests(null);
        VisualsRuntime.Reset(null);
    }

    private static CharacterLook Game => CharacterCatalog.Presets.First(p => p.Offered).Look;
    private BodyShape? Shown => _host.PreviewShapes.Count == 0 ? null : BodyShape.Uniform(_host.PreviewShapes[^1].Height);
    private static CharacterLook Now => CharacterEditor.CurrentLook!;

    private void Open(uint mode = CharacterEditorNative.ModeBarber)
    {
        _host.EnqueueOpened(mode, mode == CharacterEditorNative.ModeCreator ? new Guid(1, 2, 3, new byte[8]) : Guid.Empty, "", Game);
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
    }

    private void Close(bool applied, uint mode = CharacterEditorNative.ModeBarber)
    {
        _host.EnqueueClosed(mode, applied, _host.CharacterGuid, "");
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
    }

    [Theory]
    [InlineData(CharacterEditorNative.ModeCreator)]
    [InlineData(CharacterEditorNative.ModeBarber)]
    public void Without_a_shape_native_hears_nothing(uint mode)
    {
        Open(mode);
        CharacterEditor.SetDraft(Now with { NewProportions = !Now.NewProportions });
        CharacterEditor.SetPreview(Now);
        CharacterEditor.ClearPreview();
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Close(true, mode);
        foreach (var hud in Enum.GetValues<HudScreen>()) CharacterEditorRuntime.OnUiFrame(hud);
        Assert.Empty(_host.PreviewShapes);
    }

    [Theory]
    [InlineData(CharacterEditorNative.ModeCreator, true)]
    [InlineData(CharacterEditorNative.ModeCreator, false)]
    [InlineData(CharacterEditorNative.ModeBarber, true)]
    [InlineData(CharacterEditorNative.ModeBarber, false)]
    public void The_figure_follows_the_slider_and_goes_back_when_the_screen_closes(uint mode, bool applied)
    {
        Open(mode);
        foreach (var length in new[] { 1.1f, 1.2f, 1.2f, 1.3f })
            CharacterEditor.SetDraft(Now with { Shape = new() { Height = 1.1f, Proportions = new() { Legs = new(length, 1f) } } });
        Assert.Equal(3, _host.PreviewShapes.Count);   // at once, and the same one only once
        Assert.All(_host.PreviewShapes, s => Assert.Equal(1.1f, s.Height));
        Assert.NotEmpty(_host.PreviewShapes[^1].Bones);
        Assert.Contains(_host.PreviewShapes[^1].Bones, b => b.Length == 1.3f);
        CharacterEditor.SetDraft(Now with { Shape = BodyShape.Normal });
        Assert.True(_host.PreviewShapes[^1].IsGame);
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        Close(applied, mode);
        Assert.True(_host.PreviewShapes[^1].IsGame);
        if (mode == CharacterEditorNative.ModeCreator && applied) Assert.Equal(Tall, Assert.Single(_host.SavedOverlays).Overlay.ShapeOf());
        else Assert.Empty(_host.SavedOverlays);
    }

    [Fact]
    public void The_barber_shows_the_own_size_until_a_draft_names_one_and_again_after_it()
    {
        _host.OwnShape = Small;
        Open();
        Assert.Equal(Small, Shown);
        Assert.Equal(Small, Now.Shape);
        CharacterEditor.SetDraft(Now with { NewProportions = !Now.NewProportions });   // names no size
        Assert.Single(_host.PreviewShapes);
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        Assert.Equal(Tall, Shown);
        CharacterEditor.SetDraft(Now with { Shape = BodyShape.Normal });   // the game's size is one too
        Assert.Equal(BodyShape.Normal, Shown);
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        Close(applied: false);
        Assert.True(_host.PreviewShapes[^1].IsGame);
        Open();
        Assert.Equal(Small, Shown);
    }

    [Fact]
    public void A_new_character_starts_with_the_games_size()
    {
        _host.OwnShape = Small;
        Open(CharacterEditorNative.ModeCreator);
        Assert.Empty(_host.PreviewShapes);
        Assert.Equal(BodyShape.Normal, Now.Shape);
    }

    [Fact]
    public void The_shape_stays_when_the_player_picks_another_body()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        var other = CharacterCatalog.Presets.First(p => p.Offered && p.Look.Body != Game.Body).Look;
        other.EncodeComponent(_host.DraftSetup);
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Equal((other.Body, Tall), (Now.Body, Now.Shape));
        Assert.Equal(Tall, Shown);
        Assert.Single(_host.PreviewShapes);
    }

    [Fact]
    public void Of_two_mods_the_last_draft_shows_and_unloading_one_keeps_the_draft()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        _owner = 102;
        CharacterEditor.SetDraft(Now with { Shape = Small });
        Assert.Equal(Small, Shown);
        CharacterEditorRuntime.OnOwnerUnloaded(102);   // reloaded with the screen open: the draft is the player's
        Assert.Equal(Small, Shown);
        Assert.Equal(Small, Now.Shape);
    }

    [Fact]
    public void A_mods_preview_shape_is_over_the_draft_and_goes_with_its_mod()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        CharacterEditor.SetPreviewShape(Small);
        Assert.Equal((Small, Small), (Shown, CharacterEditor.PreviewShape));
        Assert.Equal(Tall, Now.Shape);   // nothing staged
        _owner = 102;
        CharacterEditor.SetPreviewShape(BodyShape.Uniform(1.5f));
        Assert.Equal(1.5f, Shown!.Height);
        CharacterEditorRuntime.OnOwnerUnloaded(102);
        Assert.Equal(Small, Shown);
        _owner = 101;
        CharacterEditor.ClearPreview();
        Assert.Equal((Tall, (BodyShape?)null), (Shown, CharacterEditor.PreviewShape));
        CharacterEditor.SetPreviewShape(Small);
        CharacterEditor.SetPreviewShape(null);
        Assert.Equal(Tall, Shown);
        CharacterEditor.SetPreviewShape(Small);
        Close(applied: true);
        Assert.Null(CharacterEditor.PreviewShape);
        Assert.True(_host.PreviewShapes[^1].IsGame);
    }

    [Fact]
    public void A_previewed_look_shows_its_size_only_when_it_has_one()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        CharacterEditor.SetPreview(Game);   // a preset's look, say
        Assert.Equal(Tall, Shown);
        CharacterEditor.SetPreview(Game with { Shape = Small });
        Assert.Equal(Small, Shown);
        CharacterEditor.SetPreview((CharacterLook?)null);
        Assert.Equal(Tall, Shown);
    }

    [Theory]
    [InlineData(HudScreen.Backpack, true)]
    [InlineData(HudScreen.Character, true)]
    [InlineData(HudScreen.InGameMenu, true)]
    [InlineData(HudScreen.ItemTinting, true)]
    [InlineData(HudScreen.Journal, false)]   // it can show somebody else
    [InlineData(HudScreen.InGame, false)]
    public void Pages_with_the_own_figure_show_the_own_size(HudScreen page, bool shown)
    {
        _host.OwnShape = Small;
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        CharacterEditorRuntime.OnUiFrame(page);
        Assert.Equal(shown ? Small : null, Shown);
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Equal(shown ? 2 : 0, _host.PreviewShapes.Count);
    }

    [Fact]
    public void A_size_that_changes_or_a_world_that_ends_is_seen_with_the_next_frame()
    {
        _host.OwnShape = Small;
        CharacterEditorRuntime.OnUiFrame(HudScreen.Backpack);
        _host.OwnShape = Tall;
        CharacterEditorRuntime.OnUiFrame(HudScreen.Backpack);
        Assert.Equal(Small, Shown);   // nobody said it changed: it isn't asked for each frame
        CharacterEditorShape.OwnMayHaveChanged(any: true);
        CharacterEditorRuntime.OnUiFrame(HudScreen.Backpack);
        Assert.Equal(Tall, Shown);
        (_host.OwnShape, _host.ClientWorldSession, _host.LocalPlayer) = (BodyShape.Normal, 0, EntityId.None);
        CharacterEditorRuntime.OnUiFrame(HudScreen.Backpack);
        Assert.True(_host.PreviewShapes[^1].IsGame);
    }

    [Fact]
    public void Where_the_game_cant_draw_it_the_draft_still_holds_it()
    {
        _host.PreviewShapeAvailable = false;
        Assert.False(CharacterEditor.PreviewShapeAvailable);
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        Assert.Equal(Tall, Now.Shape);
        Assert.Empty(_host.PreviewShapes);
        Assert.Throws<KilnUnavailableException>(() => CharacterEditor.SetPreviewShape(Tall));
        CharacterEditor.SetPreviewShape(null);
    }

    [Fact]
    public void A_size_far_from_the_games_is_shown_and_warned_about_once()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = BodyShape.Uniform(2f) });
        Assert.Empty(_host.Logs);
        CharacterEditor.SetDraft(Now with { Shape = BodyShape.Uniform(5f) });
        CharacterEditor.SetDraft(Now with { Shape = BodyShape.Uniform(0.1f) });
        Assert.Equal(0.1f, Shown!.Height);
        Assert.StartsWith("Warn: the character preview shows a size outside", Assert.Single(_host.Logs));
    }

    [Fact]
    public void A_late_shape_does_not_survive_into_the_next_screen()
    {
        Open();
        Close(false);
        CharacterEditor.SetPreviewShape(Tall);
        Assert.Null(CharacterEditor.PreviewShape);
        Open();
        Assert.Empty(_host.PreviewShapes);
    }

    [Fact]
    public void Closing_during_a_preview_call_cannot_install_it_on_the_next_screen()
    {
        Open();
        CharacterEditorRuntime.CallerOwnerOverride = () =>
        {
            Close(false);
            Open();
            return _owner;
        };
        CharacterEditor.SetPreviewShape(Tall);
        Assert.Null(CharacterEditor.PreviewShape);
        Assert.Empty(_host.PreviewShapes);
    }

    [Fact]
    public void An_inventory_preview_ends_with_its_page_and_world()
    {
        CharacterEditorRuntime.OnUiFrame(HudScreen.Backpack);
        CharacterEditor.SetPreviewShape(Tall);
        Assert.Equal(Tall, Shown);
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Null(CharacterEditor.PreviewShape);
        CharacterEditorRuntime.OnUiFrame(HudScreen.Character);
        Assert.True(_host.PreviewShapes[^1].IsGame);
        CharacterEditor.SetPreviewShape(Small);
        _host.ClientWorldSession++;
        CharacterEditorRuntime.OnUiFrame(HudScreen.Character);
        Assert.Null(CharacterEditor.PreviewShape);
        Assert.True(_host.PreviewShapes[^1].IsGame);
    }

    [Fact]
    public void A_new_creator_does_not_copy_or_displace_a_finished_draft_waiting_for_the_pump()
    {
        const uint creator = CharacterEditorNative.ModeCreator;
        Open(creator);
        var first = _host.CharacterGuid;
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, LookItemRef.None) with { Shape = Tall });
        _host.EnqueueClosed(creator, true, first, "");
        var second = Guid.NewGuid();
        _host.EnqueueOpened(creator, second, "", Game);
        var next = Now;
        CharacterEditor.SetDraft(next with { Shape = Small });
        CharacterEditorRuntime.Pump();
        Close(true, creator);
        Assert.Collection(_host.SavedOverlays,
            a => { Assert.Equal(first, a.Id); Assert.Equal(Tall, a.Overlay.ShapeOf()); },
            b => { Assert.Equal(second, b.Id); Assert.Equal(Small, b.Overlay.ShapeOf()); Assert.Null(b.Overlay.Parts); });
        Assert.Equal(Game, next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_shape_does_not_follow_a_creator_slot_change_before_the_next_open_event(bool staged)
    {
        Open(CharacterEditorNative.ModeCreator);
        if (staged) CharacterEditor.SetDraft(Now with { Shape = Tall });
        else CharacterEditor.SetPreviewShape(Tall);
        Assert.Equal(Tall, Shown);
        _host.Slot++;
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Equal(BodyShape.Normal, Shown);
        Assert.Null(CharacterEditor.PreviewShape);
    }

    [Fact]
    public void The_barbers_draft_does_not_show_in_another_world()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        _host.ClientWorldSession++;
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Equal(BodyShape.Normal, Shown);
        Assert.Equal(BodyShape.Normal, Now.Shape);
    }

    [Fact]
    public void A_failed_shape_link_is_removed_even_on_an_unchanged_page()
    {
        Open();
        CharacterEditor.SetDraft(Now with { Shape = Tall });
        _host.PreviewShapeAvailable = false;
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Equal(BodyShape.Normal, Shown);
    }

    [Fact]
    public void Unused_previews_do_not_poll_the_world_on_each_picture()
    {
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        _host.SessionReads = 0;
        for (var i = 0; i < 10; ++i) CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Equal(0, _host.SessionReads);
    }

    [Fact]
    public void A_second_open_without_a_close_releases_the_old_temporary_size()
    {
        Open(CharacterEditorNative.ModeCreator);
        CharacterEditor.SetPreviewShape(Tall);
        _host.EnqueueOpened(CharacterEditorNative.ModeCreator, Guid.NewGuid(), "", Game);
        CharacterEditorRuntime.OnUiFrame(HudScreen.InGame);
        Assert.Null(CharacterEditor.PreviewShape);
        Assert.Equal(BodyShape.Normal, Shown);
    }
}
