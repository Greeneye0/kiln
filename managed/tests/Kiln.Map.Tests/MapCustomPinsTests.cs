// SPDX-License-Identifier: MIT
// MapCustomPins (since 1.0, experimental KILNX002): custom pin kind registration, readback, mod unload cleanup,
// late calls, player place/edit/remove, per-character atomic JSON persistence with .prev recovery, mod-removed
// fallback preservation (player pins never lost), hit testing, MapMenu integration, and click-to-edit.
using System.Numerics;
using Kiln;
using Kiln.TestKit;
using Xunit;

#pragma warning disable KILNX002

namespace MapTests;

public sealed class MapCustomPinsTests : MapTestBase, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("kiln-custom-pins-").FullName;
    private readonly List<ModContext> _mods = [];
    private readonly List<MapCustomPin> _synced = [];
    private readonly List<string> _removedMarkers = [];
    private string? _charKey = "11111111222233334444555555555555";

    public MapCustomPinsTests()
    {
        MapCustomPinStore.ResetForTests();
        MapRuntime.IsClientOverride = () => true;
        MapCustomPinStore.DirectoryOverride = _dir;
        MapCustomPinStore.CharacterKeyOverride = () => _charKey;
        MapCustomPinStore.SyncMarkerOverride = p => _synced.Add(p);
        MapCustomPinStore.RemoveMarkerOverride = id => _removedMarkers.Add(id);
        MapCustomPinStore.ClearMarkersOverride = () => _synced.Clear();
    }

    public new void Dispose()
    {
        foreach (var m in _mods) m.Retire();
        MapCustomPinStore.ResetForTests();
        base.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private ModContext Mod(string id, ulong owner)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", _dir), owner, _dir);
        _mods.Add(mod);
        return mod;
    }

    private static T As<T>(ModContext? mod, Func<T> fn)
    {
        var prev = ModContext.CurrentMod;
        var prevCaller = MapMenuModel.TestCaller;
        MapMenuModel.TestCaller = null;
        ModContext.CurrentMod = mod;
        try { return fn(); }
        finally
        {
            ModContext.CurrentMod = prev;
            MapMenuModel.TestCaller = prevCaller;
        }
    }

    private static readonly MarkerIcon Chest = new(0xffe5e444u);
    private static readonly WorldPosition Spot = new(3670, 820, 1500);

    [Fact]
    public void Register_readback_place_edit_remove_and_events_work_end_to_end()
    {
        var mod = Mod("herbalist", 501);
        var events = new List<MapCustomPinChangedEvent>();
        As(mod, () => { MapCustomPins.Changed += events.Add; return 0; });

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("herb", "Herb Spot", Chest)
        {
            IconPng = png,
            DefaultRgba = 0x99d999ffu,
            ShowOnCompass = true,
        }));

        Assert.True(MapCustomPins.Available);
        Assert.Equal(_charKey, MapCustomPins.ActiveCharacter);
        var kind = MapCustomPins.FindKind("herbalist", "herb");
        Assert.NotNull(kind);
        Assert.Equal(("herbalist:herb", "Herb Spot", Chest, 0x99d999ffu, true, false, true),
            (kind.FullId, kind.DisplayName, kind.FallbackIcon, kind.DefaultRgba, kind.ShowOnCompass, kind.ShowInWorld, kind.HasCustomIcon));
        Assert.Single(MapCustomPins.Kinds);

        var pin = MapCustomPins.Place(kind, Spot, "Saffron patch");
        Assert.Equal("Saffron patch", pin.DisplayName);
        Assert.Equal(pin, MapCustomPins.Get(pin.Id));
        Assert.Single(MapCustomPins.Pins);
        Assert.Contains(_synced, p => p.Id == pin.Id);

        var edited = MapCustomPins.Update(pin.Id, note: "Saffron + Chamomile", rgba: 0x9a732bffu, showInWorld: true);
        Assert.NotNull(edited);
        Assert.Equal(("Saffron + Chamomile", 0x9a732bffu, true, true),
            (edited.Note, edited.Rgba, edited.ShowOnCompass, edited.ShowInWorld));
        Assert.Equal(edited, MapCustomPins.Get(pin.Id));

        Assert.True(MapCustomPins.Remove(pin.Id));
        Assert.Null(MapCustomPins.Get(pin.Id));
        Assert.Empty(MapCustomPins.Pins);
        Assert.Contains(pin.Id, _removedMarkers);
        Assert.Equal([MapCustomPinChangeKind.Loaded, MapCustomPinChangeKind.Added, MapCustomPinChangeKind.Updated, MapCustomPinChangeKind.Removed],
            events.Select(e => e.Kind));
    }

    private MapCustomPinKind CaveKind()
    {
        var mod = Mod("cartographer", 502);
        As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("cave", "Hidden Cave", Chest) { IconPng = [0x89, 0x50, 0x4E, 0x47] }));
        return MapCustomPins.FindKind("cartographer", "cave")!;
    }

    [Fact]
    public void A_change_for_a_character_that_is_no_longer_the_active_one_changes_and_writes_nothing()
    {
        // a mod's Place that read the character just before the player left wrote [its pin] over that character's file
        var kind = CaveKind();
        var p1 = MapCustomPins.Place(kind, Spot, "Amber vein");
        var first = _charKey!;
        _charKey = "aaaaaaaabbbbccccddddeeeeeeeeeeee";
        Assert.Empty(MapCustomPins.Pins);  // the second character is the active one now
        Assert.Null(MapCustomPinStore.ChangeFor(first, l => { l.Add(p1 with { Id = "late" }); return true; }, out _));
        Assert.Empty(MapCustomPins.Pins);
        _charKey = first;
        Assert.Equal(p1.Id, Assert.Single(MapCustomPins.Pins).Id);
    }

    [Fact]
    public void An_older_list_written_after_a_newer_one_does_not_replace_it()
    {
        // two changes at once take their lists in one order and could write them in the other: the older one won
        var kind = CaveKind();
        var p1 = MapCustomPins.Place(kind, Spot, "First");
        var older = MapCustomPins.Pins.ToArray();
        var p2 = MapCustomPins.Place(kind, Spot with { X = 3700 }, "Second");
        Assert.True(MapCustomPinStore.SaveFile(_charKey!, older, seq: 1));  // the first Place's list, written last
        var first = _charKey!;
        _charKey = "aaaaaaaabbbbccccddddeeeeeeeeeeee";
        Assert.Empty(MapCustomPins.Pins);
        _charKey = first;
        Assert.Equal([p1.Id, p2.Id], MapCustomPins.Pins.Select(p => p.Id));
    }

    [Fact]
    public void Pins_persist_per_character_and_never_disappear_when_mod_is_removed()
    {
        var mod = Mod("cartographer", 502);
        var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("cave", "Hidden Cave", Chest)
        {
            IconPng = [0x89, 0x50, 0x4E, 0x47],
            DefaultRgba = 0x66ccccffu,
        }));
        var kind = MapCustomPins.FindKind("cartographer", "cave")!;
        var p1 = MapCustomPins.Place(kind, Spot, "Amber vein");
        var p2 = MapCustomPins.Place(kind, new WorldPosition(4000, 810, 1600), "");
        Assert.Equal("Hidden Cave", p2.DisplayName);  // empty note falls back to KindDisplayName, never empty

        // Switch to a second character: isolated pin set!
        _charKey = "aaaaaaaabbbbccccddddeeeeeeeeeeee";
        Assert.Empty(MapCustomPins.Pins);
        var otherPin = MapCustomPins.Place(kind, new WorldPosition(1000, 500, 1000), "Alt camp");
        Assert.Single(MapCustomPins.Pins);

        // Unload/remove the mod AND simulate a fresh game session on the first character without the mod loaded!
        reg.Dispose();
        mod.Retire();
        Assert.Empty(MapCustomPins.Kinds);

        _charKey = "11111111222233334444555555555555";
        var reloaded = MapCustomPins.Pins;
        Assert.Equal(2, reloaded.Count);
        Assert.Contains(reloaded, p => p.Id == p1.Id && p.Note == "Amber vein" && p.FallbackIcon == Chest && p.KindDisplayName == "Hidden Cave");
        Assert.Contains(reloaded, p => p.Id == p2.Id && p.DisplayName == "Hidden Cave");
        // Player can STILL edit and remove pins after the defining mod is gone!
        var updated = MapCustomPins.Update(p1.Id, note: "Still editable without mod");
        Assert.NotNull(updated);
        Assert.Equal("Still editable without mod", updated.Note);
        Assert.True(MapCustomPins.Remove(p2.Id));
        Assert.Single(MapCustomPins.Pins);

        // Second character still has its own pin untouched
        _charKey = "aaaaaaaabbbbccccddddeeeeeeeeeeee";
        Assert.Equal(otherPin.Id, Assert.Single(MapCustomPins.Pins).Id);
    }

    [Fact]
    public void Corrupt_file_falls_back_to_prev_backup_without_losing_pins()
    {
        var mod = Mod("backup.mod", 503);
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ruin", "Ruin", Chest)));
        var kind = MapCustomPins.FindKind("backup.mod", "ruin")!;
        var p1 = MapCustomPins.Place(kind, Spot, "First");
        var p2 = MapCustomPins.Place(kind, Spot with { X = 3700 }, "Second");  // writes p1 into .prev, p1+p2 into main
        var path = MapCustomPinStore.PathOf(_charKey!);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(path + ".prev"));

        // Corrupt the main file and switch characters back to force reload
        File.WriteAllText(path, "{broken json!!!");
        var origKey = _charKey;
        _charKey = null;
        _ = MapCustomPins.Pins;
        _charKey = origKey;
        var recovered = MapCustomPins.Pins;
        Assert.Contains(recovered, p => p.Id == p1.Id && p.Note == "First");
        Assert.NotEqual(p2.Id, recovered[0].Id);  // .prev held the last good commit before p2
    }

    [Fact]
    public void Menu_and_click_integration_offer_place_edit_remove_and_hit_test()
    {
        var mod = Mod("map.ui", 504);
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("shrine", "Shrine", Chest)));
        var kind = MapCustomPins.FindKind("map.ui", "shrine")!;
        var view = ViewOf(Data());

        // Right-click on empty ground builds "Place custom pin" submenu with the registered kind
        var groundClick = new MapClick(MapButton.Right, KeyMods.None, new Vector2(500, 500), Spot, null, view);
        var groundMenu = MapMenuModel.Build(groundClick);
        var placeRow = Assert.Single(groundMenu, i => i.Label == "Place custom pin");
        Assert.Contains(placeRow.Children, c => c.Label == "Shrine");

        // Place a pin at Spot and hit-test at its projected screen pixel
        var pin = MapCustomPins.Place(kind, Spot, "Ancient Shrine");
        var px = view.WorldToScreen(Spot);
        Assert.Equal(pin.Id, MapCustomPinUi.HitTest(view, px)?.Id);

        // Right-click on the pin builds Edit & Remove rows
        var pinClick = new MapClick(MapButton.Right, KeyMods.None, px, Spot, null, view);
        var pinMenu = MapMenuModel.Build(pinClick);
        Assert.Contains(pinMenu, i => i.Label.StartsWith("Edit pin", StringComparison.Ordinal));
        Assert.Contains(pinMenu, i => i.Label.StartsWith("Remove pin", StringComparison.Ordinal));

        // OpenEditWindow opens editor model cleanly even without live UI overlay
        Assert.True(MapCustomPins.OpenEditWindow(pin.Id));
        Assert.True(MapCustomPinUi.IsEditorOpen);
        MapCustomPinUi.CloseWindow();
        Assert.False(MapCustomPinUi.IsEditorOpen);
    }

    [Fact]
    public void Validation_and_late_calls_are_enforced()
    {
        var mod = Mod("validate.mod", 505);
        Assert.Throws<ArgumentNullException>(() => As(mod, () => MapCustomPins.RegisterKind(null!)));
        Assert.Throws<ArgumentException>(() => As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("bad id", "Name", Chest))));
        Assert.Throws<ArgumentException>(() => As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ok", "   ", Chest))));
        Assert.Throws<ArgumentException>(() => As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ok", "Name", MarkerIcon.None))));
        Assert.Throws<ArgumentException>(() => As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ok", "Name", Chest) { IconPng = [] })));
        Assert.Throws<ArgumentException>(() => As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ok", "Name", Chest) { IconPath = "does-not-exist.png" })));

        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ok", "Valid", Chest)));
        var kind = MapCustomPins.FindKind("validate.mod", "ok")!;
        Assert.Throws<ArgumentException>(() => MapCustomPins.Place(kind, new WorldPosition(99999, 0, 0)));
        Assert.Throws<ArgumentException>(() => MapCustomPins.Place(kind, Spot, new string('x', MapCustomPins.MaxNoteBytes + 1)));

        // Dedicated server / no active character refuses Place cleanly
        _charKey = null;
        Assert.Throws<InvalidOperationException>(() => MapCustomPins.Place(kind, Spot));
        Assert.False(MapCustomPins.OpenCreateWindow(kind, Spot));

        // Late call registers nothing
        var lateMod = Mod("late.pin", 506);
        var prevCaller = MapMenuModel.TestCaller;
        MapMenuModel.TestCaller = null;
        try
        {
            LateCalls.LateCall(lateMod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("late", "Late", Chest)).Dispose(),
                () => $"kinds={MapCustomPins.Kinds.Count}",
                LateCallShapes.OnTick | LateCallShapes.DeadOnWorker,
                e => e is InvalidOperationException && e.Message.Contains("is unloading", StringComparison.Ordinal));
            LateCalls.LateCall(lateMod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("late", "Late", Chest)).Dispose(),
                () => $"kinds={MapCustomPins.Kinds.Count}",
                LateCallShapes.NullUnderFlow, static _ => false);
        }
        finally { MapMenuModel.TestCaller = prevCaller; }
        Assert.Null(MapCustomPins.FindKind("late.pin", "late"));
    }

    [Fact]
    public void HasSavedFilesOnDisk_detects_saved_pin_files_for_auto_load_without_mod()
    {
        Assert.False(MapCustomPinStore.HasSavedFilesOnDisk());
        MapMenuModel.TestCaller = ("mod.map", "Map Mod");
        using var reg = MapCustomPins.RegisterKind(new MapCustomPinKindSpec("herb", "Herb", Chest));
        var pin = MapCustomPins.Place(MapCustomPins.FindKind("mod.map", "herb")!, new WorldPosition(1, 2, 3), "Keep me");
        Assert.True(MapCustomPinStore.HasSavedFilesOnDisk());

        // Removing the last pin leaves an empty file on disk, so future launches should not arm map hooks for 0 pins
        Assert.True(MapCustomPins.Remove(pin.Id));
        Assert.False(MapCustomPinStore.HasSavedFilesOnDisk());
    }

    [Fact]
    public void HitTest_reads_snapshot_without_triggering_EnsureActiveCharacter_or_disk_io()
    {
        var mod = Mod("snapshot.mod", 507);
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("camp", "Camp", Chest)));
        var kind = MapCustomPins.FindKind("snapshot.mod", "camp")!;
        var pin = MapCustomPins.Place(kind, Spot, "Safe camp");
        var view = ViewOf(Data());
        var px = view.WorldToScreen(Spot);

        var keyReads = 0;
        MapCustomPinStore.CharacterKeyOverride = () => { keyReads++; return _charKey; };
        var hit = MapCustomPinUi.HitTest(view, px);
        Assert.Equal(pin.Id, hit?.Id);
        Assert.Equal(0, keyReads);
    }

    [Fact]
    public void RegisterKind_wraps_unreadable_IconPath_and_marker_click_does_not_open_ground_only_pin_menu()
    {
        var mod = Mod("path.mod", 508);
        // Passing a directory or empty file as IconPath must fail with ArgumentException
        Assert.Throws<ArgumentException>(() => As(mod, () =>
            MapCustomPins.RegisterKind(new MapCustomPinKindSpec("badpath", "Bad", Chest) { IconPath = _dir })));
        var emptyFile = Path.Combine(_dir, "empty.png");
        File.WriteAllBytes(emptyFile, []);
        Assert.Throws<ArgumentException>(() => As(mod, () =>
            MapCustomPins.RegisterKind(new MapCustomPinKindSpec("emptypath", "Empty", Chest) { IconPath = emptyFile })));

        // Right-clicking a regular Kiln marker when only custom pin kinds are registered must NOT claim OpenedMenu
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("herb", "Herb", Chest)));
        using var bind = As(mod, () => MapGameMenu.Rebind(MapTrigger.RightClickWith(KeyMods.Shift)));
        var view = ViewOf(Data());
        Markers.Add(new MapMarkerRow(MarkerSource.Local, Chest.Id, Spot, "other.mod", "m1"));
        var px = view.WorldToScreen(Spot);
        MapClick? seen = null;
        Action<MapClick> handler = c => seen = c;
        As(mod, () => { Map.Clicked += handler; return 0; });
        try
        {
            MapRuntime.Press(MapButton.Right, KeyMods.None, px);
            T.RunAll();
            Assert.NotNull(seen);
            Assert.False(seen!.OpenedMenu);
        }
        finally
        {
            Map.Clicked -= handler;
        }
    }

    [Fact]
    public void Hosted_world_and_character_keys_isolate_pins_and_upgrade_provisional_world()
    {
        var mod = Mod("hosted.mod", 509);
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("base", "Base", Chest)));
        var kind = MapCustomPins.FindKind("hosted.mod", "base")!;

        var worldA = "11111111-1111-1111-1111-111111111111";
        var worldB = "22222222-2222-2222-2222-222222222222";
        var worldC = "33333333-3333-3333-3333-333333333333";
        var char1 = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var char2 = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

        MapCustomPinStore.ClientPinContext current = default;
        MapCustomPinStore.CharacterKeyOverride = null;
        MapCustomPinStore.ContextOverride = () => current;

        current = new(true, true, true, 1, new EntityId(10), worldA, char1, null, Guid.Empty, null, null, "Aldric");
        Assert.Equal("w-11111111111111111111111111111111__c-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", MapCustomPins.ActiveCharacter);
        var pA1 = MapCustomPins.Place(kind, Spot, "World A Char 1");

        // Different world, same character -> isolated
        current = current with { WorldSession = 2, HostedWorldId = worldB };
        Assert.Equal("w-22222222222222222222222222222222__c-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", MapCustomPins.ActiveCharacter);
        Assert.Empty(MapCustomPins.Pins);
        var pB1 = MapCustomPins.Place(kind, Spot, "World B Char 1");

        // Same world A, different character -> isolated
        current = current with { WorldSession = 3, HostedWorldId = worldA, HostedCharacterId = char2 };
        Assert.Equal("w-11111111111111111111111111111111__c-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", MapCustomPins.ActiveCharacter);
        Assert.Empty(MapCustomPins.Pins);
        var pA2 = MapCustomPins.Place(kind, Spot, "World A Char 2");

        // Back to World A + Char 1 -> still only pA1
        current = current with { WorldSession = 4, HostedWorldId = worldA, HostedCharacterId = char1 };
        Assert.Equal(pA1.Id, Assert.Single(MapCustomPins.Pins).Id);
        Assert.NotEqual(pB1.Id, pA1.Id);
        Assert.NotEqual(pA2.Id, pA1.Id);

        // Brand-new world before first save (WorldId null) -> provisional hosted__c-... upgraded in same session
        current = new(true, true, true, 7, new EntityId(10), null, char1, null, Guid.Empty, null, null, "Aldric");
        Assert.Equal("hosted__c-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", MapCustomPins.ActiveCharacter);
        Assert.Empty(MapCustomPins.Pins);
        var pNew = MapCustomPins.Place(kind, Spot, "Before first save");

        current = current with { HostedWorldId = worldC };
        Assert.Equal("w-33333333333333333333333333333333__c-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", MapCustomPins.ActiveCharacter);
        Assert.Equal(pNew.Id, Assert.Single(MapCustomPins.Pins).Id);

        // Next brand-new world must NOT inherit the old provisional pin
        current = new(true, true, true, 8, new EntityId(10), null, char1, null, Guid.Empty, null, null, "Aldric");
        Assert.Empty(MapCustomPins.Pins);
    }

    [Fact]
    public void Kiln_server_waits_while_connecting_and_keys_by_world_or_server_and_character()
    {
        var worldId = "44444444-4444-4444-4444-444444444444";
        var charId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

        MapCustomPinStore.ClientPinContext current = default;
        MapCustomPinStore.CharacterKeyOverride = null;
        MapCustomPinStore.ContextOverride = () => current;

        // Connecting: wait so vanilla pins never flash during Kiln handshake
        current = new(true, true, false, 1, new EntityId(10), null, Guid.Empty, NetPeerState.Connecting, Guid.Empty, null, null, "Aldric");
        Assert.Null(MapCustomPins.ActiveCharacter);

        // Kiln server Ready with world + character from CharHello
        current = new(true, true, false, 1, new EntityId(10), null, Guid.Empty, NetPeerState.Ready, charId, worldId, "srv-alpha", "Aldric");
        Assert.Equal("w-44444444444444444444444444444444__c-cccccccccccccccccccccccccccccccc", MapCustomPins.ActiveCharacter);

        // Kiln server Ready before world id is known -> falls back to server id + character id
        current = current with { RemoteWorldId = null };
        Assert.Equal("s-srv-alpha__c-cccccccccccccccccccccccccccccccc", MapCustomPins.ActiveCharacter);

        // Vanilla server with a stale ServerAdvert.ServerId from a previous Kiln server must NOT use s-srv-alpha
        current = new(true, true, false, 2, new EntityId(10), null, Guid.Empty, NetPeerState.Vanilla, Guid.Empty, null, "srv-alpha", "Aldric");
        Assert.StartsWith("vanilla__n-aldric-", MapCustomPins.ActiveCharacter);
    }

    [Fact]
    public void Vanilla_server_separates_pins_by_character_name_and_sanitizes_filenames()
    {
        var mod = Mod("vanilla.mod", 510);
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("camp", "Camp", Chest)));
        var kind = MapCustomPins.FindKind("vanilla.mod", "camp")!;

        MapCustomPinStore.ClientPinContext current = default;
        MapCustomPinStore.CharacterKeyOverride = null;
        MapCustomPinStore.ContextOverride = () => current;

        current = new(true, true, false, 1, new EntityId(10), null, Guid.Empty, NetPeerState.Vanilla, Guid.Empty, null, null, "Aldric");
        var aldricKey = MapCustomPins.ActiveCharacter!;
        Assert.StartsWith("vanilla__n-aldric-", aldricKey);
        var pAldric = MapCustomPins.Place(kind, Spot, "Aldric's camp");

        current = current with { WorldSession = 2, LocalCharacterName = "Mira" };
        var miraKey = MapCustomPins.ActiveCharacter!;
        Assert.StartsWith("vanilla__n-mira-", miraKey);
        Assert.NotEqual(aldricKey, miraKey);
        Assert.Empty(MapCustomPins.Pins);
        var pMira = MapCustomPins.Place(kind, Spot, "Mira's camp");

        // Switch back to Aldric -> only Aldric's pin
        current = current with { WorldSession = 3, LocalCharacterName = "Aldric" };
        Assert.Equal(pAldric.Id, Assert.Single(MapCustomPins.Pins).Id);
        Assert.NotEqual(pAldric.Id, pMira.Id);

        // Case, Windows reserved names, and non-ASCII names stay distinct and filename-safe
        var keys = new[] { "Alice", "alice", "CON", "英雄", "../escape" }
            .Select(name => MapCustomPinStore.ResolveStorageKey(current with { LocalCharacterName = name })!)
            .ToArray();
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        foreach (var k in keys)
        {
            Assert.StartsWith("vanilla__n-", k);
            Assert.All(k, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        }

        // Unreadable character name falls back cleanly to vanilla__unknown
        Assert.Equal("vanilla__unknown", MapCustomPinStore.ResolveStorageKey(current with { LocalCharacterName = null }));
    }

    [Fact]
    public void Marker_sync_retries_when_catalog_becomes_ready()
    {
        var mod = Mod("retry.mod", 511);
        using var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("ore", "Ore", Chest)));
        var kind = MapCustomPins.FindKind("retry.mod", "ore")!;

        var attempts = 0;
        var ready = false;
        MapCustomPinStore.IconsReadyOverride = () => ready;
        MapCustomPinStore.SyncMarkerResultOverride = _ =>
        {
            attempts++;
            return ready
                ? new MarkerResult(true, null, true, 0, 0, 1)
                : new MarkerResult(false, "catalog loading", false, 0, 1, 0);
        };

        MapCustomPins.Place(kind, Spot, "Copper");
        Assert.Equal(1, attempts);

        // Not ready yet: a single Step does not hammer SetKiln
        MapCustomPinStore.Step();
        Assert.Equal(1, attempts);

        // Catalog becomes ready: next Step retries immediately and succeeds
        ready = true;
        MapCustomPinStore.Step();
        Assert.Equal(2, attempts);

        // Once clean, further Steps do zero marker sync work
        for (var i = 0; i < 30; i++) MapCustomPinStore.Step();
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void Corrupt_pin_entries_in_saved_json_are_skipped_or_clamped_safely()
    {
        var longNote = new string('é', 200); // 400 UTF-8 bytes (> 256)
        var path = MapCustomPinStore.PathOf(_charKey!);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
        {
          "format": 1,
          "character": "{{_charKey}}",
          "pins": [
            {"id":"p1","modId":"m","kindId":"k","kindDisplayName":"Spot","fallbackIcon":0,"x":100,"y":50,"z":200,"note":"{{longNote}}","rgba":4294967295},
            {"id":"p1","modId":"m","kindId":"k","kindDisplayName":"Dup","fallbackIcon":1,"x":100,"y":50,"z":200,"note":"duplicate"},
            {"id":"p2","modId":"m","kindId":"k","kindDisplayName":"OOB","fallbackIcon":1,"x":99999,"y":50,"z":200,"note":"out of bounds"},
            {"id":"","modId":"m","kindId":"k","x":100,"y":50,"z":200}
          ]
        }
        """);

        var pins = MapCustomPins.Pins;
        var loaded = Assert.Single(pins);
        Assert.Equal("p1", loaded.Id);
        Assert.Equal(MapCustomPins.DefaultFallbackIconId, loaded.FallbackIcon.Id);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(loaded.Note) <= MapCustomPins.MaxNoteBytes);
        Assert.DoesNotContain('\uFFFD', loaded.Note);
    }

    [Fact]
    public void Step_is_a_noop_when_unused_by_any_mod_or_saved_file()
    {
        var keyReads = 0;
        MapCustomPinStore.CharacterKeyOverride = () => { keyReads++; return _charKey; };

        // No kinds registered, no saved files, no subscribers, no editor -> Step does zero work
        MapCustomPinStore.Step();
        Assert.Equal(0, keyReads);

        // Once a mod registers a kind, Step activates; when it unloads with 0 pins saved, Step returns to zero work
        var mod = Mod("noop.mod", 512);
        var reg = As(mod, () => MapCustomPins.RegisterKind(new MapCustomPinKindSpec("tmp", "Tmp", Chest)));
        MapCustomPinStore.Step();
        Assert.Equal(1, keyReads);

        reg.Dispose();
        mod.Retire();
        MapCustomPinStore.Step();
        Assert.Equal(1, keyReads);
    }

    [Fact]
    public void An_icon_loaded_for_a_kind_removed_meanwhile_is_freed_not_kept()
    {
        // the map draws on the render thread from a snapshot of the kinds: a kind its mod removed (or that unloaded) while its
        // icon loaded got the new image after the removal freed the old one, and nothing freed that one
        var entry = new MapCustomPinStore.KindEntry
        {
            Owner = null,
            Info = new MapCustomPinKind("m", "k", "K", new MarkerIcon(1), 0xffffffff, false, false, true),
            PngBytes = [1, 2, 3],
        };
        var loaded = new UiImage { Handle = 77 };
        MapCustomPinUi.LoadOverride = _ =>
        {
            entry.Live = false;  // the removal ran while the image loaded
            return loaded;
        };
        try
        {
            Assert.Null(MapCustomPinUi.EnsureImage(entry));
            Assert.Null(entry.LoadedImage);
            Assert.Equal(0ul, loaded.Handle);  // freed
        }
        finally
        {
            MapCustomPinUi.LoadOverride = null;
        }
    }
}
