// SPDX-License-Identifier: MIT
// Text on placed things (1.0), the server's side and the messages with no game: what a block lowers to, that nothing runs without
// one, setting and refusing, the record through a restart, a mod's absence and an undo, copies, who may type, and what the players'
// games are told. The drawing: managed/tests/Kiln.Ui.Tests/SurfaceTextTests.cs.
using System.Numerics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("container rules")]  // both stand on ServiceEntityData.Store
public sealed class PlacedTextTests : IDisposable
{
    private static readonly Guid Sign = Guid.Parse("22222222-0000-4000-8000-000000000001"), Grave = Guid.Parse("22222222-0000-4000-8000-000000000002");
    private static readonly EntityId A = new(100), B = new(101), Table = new(102), Player = new(3);
    private const uint SignItem = 77, GraveItem = 78;

    private sealed class Game : ITextWorld
    {
        public readonly Dictionary<uint, (Guid Template, uint Item, TextPose Pose)> Things = [];
        public readonly Dictionary<uint, uint> Lives = [];
        public readonly List<KilnEvent> Posted = [];
        public readonly List<(EntityId Player, TextAsk Ask)> Windows = [];
        public readonly List<TextAnswer> Answers = [];
        public readonly List<string> Told = [], Lines = [];
        public Action<PlacedTextChangingEvent>? Changing;
        public WorldPosition? Walker = new(1, 0, 1);
        public bool? Builds = true;
        public bool Kiln = true;
        public int Calls;

        public bool Running { get; set; } = true;
        public long Session { get; set; } = 1;
        public bool Exists(EntityId entity) { Calls++; return Things.ContainsKey(entity.Value); }
        public uint Incarnation(EntityId entity) => Things.ContainsKey(entity.Value) ? Lives.GetValueOrDefault(entity.Value, 1u) : 0;
        public Guid? Template(EntityId entity) => Things.TryGetValue(entity.Value, out var t) ? t.Template : null;
        public uint PlacedBy(EntityId entity) => Things.TryGetValue(entity.Value, out var t) ? t.Item : 0;
        public TextPose? Pose(EntityId entity) => Things.TryGetValue(entity.Value, out var t) ? t.Pose : null;
        public IReadOnlyList<(uint Item, EntityId Entity, WorldPosition At)> PlacedWith(IReadOnlySet<uint> items) =>
            [.. Things.Where(t => items.Contains(t.Value.Item)).Select(t => (t.Value.Item, new EntityId(t.Key), t.Value.Pose.Position))];
        public WorldPosition? PlayerAt(EntityId player) => Walker;
        public bool? MayBuild(EntityId player, WorldPosition at) => Builds;
        public string? Language(EntityId player) => "de";
        public string? ItemName(uint item, string? language) => item == SignItem ? "Schild" : null;
        public bool CanType(EntityId player) => Kiln;
        public bool Ask(EntityId player, TextAsk ask) { Windows.Add((player, ask)); return true; }
        public void Answer(EntityId player, TextAnswer answer) => Answers.Add(answer);
        public void Tell(EntityId player, string text) => Told.Add(text);
        public void Post(KilnEvent e)
        {
            Posted.Add(e);
            if (e is PlacedTextChangingEvent c) Changing?.Invoke(c);
        }
        public void Log(LogLevel level, string text) => Lines.Add(text);
        public long NowMs { get; set; } = 1000;
    }

    private sealed class Screens : ITextSink
    {
        public readonly Dictionary<uint, TextStyleRow> Styles = [];
        public readonly Dictionary<(uint Entity, uint Style), PlacedTextRow> Rows = [];
        public int Calls;
        public void Style(TextStyleRow style) { Calls++; Styles[style.Id] = style; }
        public void Set(PlacedTextRow row) { Calls++; Rows[(row.Entity, row.Style)] = row; }
        public void Clear(uint entity, uint style) { Calls++; Rows.Remove((entity, style)); }
        public void Reset() { Styles.Clear(); Rows.Clear(); }
        public void Step() { }
        public string[] Texts => [.. Rows.OrderBy(r => r.Key).Select(r => r.Value.Text)];
    }

    /// <summary>kiln.saves as the seam shows it: records by entity; those that could not be matched wait.</summary>
    private sealed class Store : ServiceEntityData.IStore
    {
        public readonly Dictionary<uint, string> Records = [];
        public readonly List<ServiceEntityData.Replay> Wait = [];
        public bool Keeps = true;
        public bool Set(EntityId entity, string scope, string key, string? json)
        {
            Assert.Equal((PlacedTextRules.Scope, PlacedTextRules.Key), (scope, key));
            if (!Keeps) return false;
            if (json is null) Records.Remove(entity.Value);
            else Records[entity.Value] = json;
            return true;
        }
        public string? Get(EntityId entity, string scope, string key) => Records.GetValueOrDefault(entity.Value);
        public IReadOnlyList<EntityId> Entities(string scope) => scope == PlacedTextRules.Scope ? [.. Records.Keys.Select(k => new EntityId(k))] : [];
        public IReadOnlyDictionary<string, string> Values(EntityId entity, string scope) => new Dictionary<string, string> { [PlacedTextRules.Key] = Records[entity.Value] };
        public bool Holds(EntityId entity, string scope, string key) => Records.ContainsKey(entity.Value);
        public IReadOnlyList<ServiceEntityData.Replay> Replays(string scope, string key) => Wait.ToArray();
        public bool Adopt(EntityId entity, string scope, string key, ServiceEntityData.Replay waiting) =>
            Wait.Contains(waiting) && Set(entity, scope, key, waiting.Json) && Wait.Remove(waiting);
    }

    private readonly Game _game = new();
    private readonly Screens _screens = new();
    private readonly Store _store = new();
    private readonly ServiceEntityData.IStore? _before = ServiceEntityData.Store;
    private ulong _step;

    public PlacedTextTests()
    {
        ServiceEntityData.Store = _store;
        PlacedTextRules.ResetForTests(_game, _screens);
        Compiler.TemplateSays = _ => default;
        _game.Things[A.Value] = (Sign, SignItem, At(1, 2, 3));
        _game.Things[B.Value] = (Sign, SignItem, At(4, 2, 3));
        _game.Things[Table.Value] = (Guid.NewGuid(), 5, At(9, 0, 0));
    }

    public void Dispose()
    {
        PlacedTextRules.ResetForTests();
        ServiceEntityData.Store = _before;
        Compiler.TemplateSays = Compiler.ReadTemplate;
        TextWindow.ResetForTests();
    }

    private static TextPose At(double x, double y, double z) => new(new(x, y, z), Quaternion.Identity, Vector3.One);
    private static TextPlace Board(string name = "text", int letters = 40, int lines = 2) =>
        new() { Name = name, At = new(0, 1, 0.05f), Width = 1, Height = 0.4f, MaxLetters = letters, Lines = lines };
    private static void Mod(params TextPlace[] places) => PlacedTextRules.SetKind("m", Sign, SignItem, "sign", places.Length == 0 ? [Board()] : places);
    private void Ticks(int n = 1) { for (var i = 0; i < n; i++) PlacedTextRules.OnTick(++_step); }
    private static PlacedTextChange Write(EntityId entity, string? text, string place = "text") => PlacedTextRules.Set(entity, place, text, EntityId.None);
    private void Restart()
    {
        PlacedTextRules.ResetForTests(_game, _screens);
        _screens.Reset();
        _game.Posted.Clear();
        foreach (var (id, json) in _store.Records) PlacedTextRules.Load(new(id), json);
    }

    // ---- nothing without a mod ----

    [Fact]
    public void Without_a_block_with_texts_nothing_runs_and_nothing_is_asked()
    {
        PlacedTextRules.Boot();
        Assert.False(PlacedTextRules.Ticking);
        PlacedTextRules.SetKind("m", Grave, GraveItem, "table", null);  // what every other placed block does
        Assert.False(PlacedTextRules.Ticking);
        PlacedTextRules.Forget("m");
        Assert.Null(PlacedTextRules.TextsOf(A));   // a container upgrade, a blueprint, the history
        Assert.False(PlacedTextRules.Ticking);
        Assert.Equal((0, 0), (_game.Calls, _screens.Calls));
        Mod();
        Assert.True(PlacedTextRules.Ticking);
    }

    [Fact]
    public void With_a_block_and_no_text_a_tick_looks_at_no_thing()
    {
        Mod();
        Ticks(200);
        Assert.Equal((0, 0), (_game.Calls, _screens.Calls));
    }

    [Fact]
    public void A_write_without_any_text_block_starts_no_pump()
    {
        PlacedTextRules.Boot();
        Assert.False(TextNet.Enqueue(Player, new(1, "no window")));
    }

    [Fact]
    public void Confirmations_are_limited_per_player()
    {
        Mod();
        PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m");
        var confirm = new TextWrite(_game.Windows.Single().Ask.Token, "typed");
        Assert.True(TextNet.Enqueue(Player, confirm));
        Assert.Equal(0, Enumerable.Range(1, 1000).Count(_ => TextNet.Enqueue(Player, confirm)));
        var other = new EntityId(4);
        PlacedTextRules.Ask(other, B, "text", TextWriteOptions.Default, "m");
        Assert.True(TextNet.Enqueue(other, new(_game.Windows.Last().Ask.Token, "other")));
        Ticks();
        Assert.Equal(["typed", "other"], _screens.Texts);
        Assert.False(TextNet.Enqueue(Player, confirm));
        _game.NowMs += 1000;
        Assert.True(TextNet.Enqueue(Player, confirm));
    }

    [Fact]
    public void Large_mark_runs_cannot_eclipse_the_rest_of_a_sign()
    {
        Assert.Equal("x", PlainText.Of(new string('\u0300', 100) + "x", 20, 2));
        var plain = PlainText.Of("x" + new string('\u035c', 200) + " y", 32, 2);
        Assert.EndsWith(" y", plain);
        Assert.InRange(plain.Length, 4, 12);
        Assert.Equal("abc", PlainText.Of("a\ufffeb\uffffc", 20, 2));
    }

    [Fact]
    public void A_window_does_not_follow_a_reused_id_or_a_reloaded_rule()
    {
        Mod(Board() with { Writers = TextWriters.Everyone });
        PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m");
        var ask = _game.Windows.Single().Ask;
        PlacedTextRules.Forget("m");
        Mod();
        Assert.False(PlacedTextRules.Written(Player, new(ask.Token, "wrong sign")).Ok);
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void The_thing_cannot_change_under_a_change_handler()
    {
        Mod();
        _game.Changing = _ => _game.Lives[A.Value] = 2;
        Assert.Equal(PlacedTextOutcome.Gone, Write(A, "old").Outcome);
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void Reads_as_well_as_writes_observe_a_new_world_before_the_next_tick()
    {
        Mod();
        Write(A, "old");
        _game.Session++;
        Assert.Empty(PlacedTextRules.All());
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Null(PropValues.Capture(A));
    }

    [Fact]
    public void Enumeration_does_not_return_a_demolished_sign_before_its_next_check()
    {
        Mod();
        Write(A, "old");
        _game.Things.Remove(A.Value);
        Assert.Empty(PlacedTextRules.All());
        Assert.Null(PlacedTextRules.Get(A, "text"));
    }

    [Fact]
    public void A_save_record_does_not_belong_to_a_different_mod()
    {
        Mod();
        PlacedTextRules.Load(A, """{"mod":"other","item":"0000004d","texts":{"text":"other sign"}}""");
        Assert.Empty(_screens.Rows);
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Empty(PlacedTextRules.All());
        Assert.Null(PropValues.Capture(A));
    }

    [Fact]
    public void Duplicate_fields_in_a_damaged_record_do_not_escape_the_reader()
    {
        Assert.Null(PlacedTextRules.Read("""{"mod":"m","texts":{"text":"one","text":"two"}}"""));
    }

    [Fact]
    public void Damaged_blueprint_fields_cost_only_their_values()
    {
        Mod();
        PropValues.Apply(A, """{"kiln:texts":{"text":"one"},"kiln:texts":{"text":"two"}}""", Player);
        PropValues.Apply(B, """{"kiln:texts":{"text":"one","text":"two"}}""", Player);
        Ticks();
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void A_reused_number_does_not_get_a_pending_blueprint_or_an_old_window()
    {
        Mod();
        PlacedTextRules.SetKind("n", Grave, GraveItem, "sign", [Board()]);
        _game.Lives[A.Value] = 0;
        PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m");
        PropValues.Apply(A, """{"kiln:texts":{"text":"copied"}}""", Player);
        _game.Things[A.Value] = (Grave, GraveItem, At(1, 2, 3));
        Ticks();
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.False(PlacedTextRules.Written(Player, new(_game.Windows.Single().Ask.Token, "new")).Ok);
    }

    [Fact]
    public void Nonfinite_player_positions_are_out_of_range()
    {
        Mod();
        _game.Walker = new(double.NaN, 1, 2);
        Assert.Equal(PlacedTextOutcome.TooFar, PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, null).Outcome);
    }

    [Fact]
    public void Late_calls_ignore_even_stale_window_options()
    {
        var mod = HostAccess.CreateContext(new ModInfo("signs", "Signs", "1.0.0", Path.GetTempPath()), 9754, Path.GetTempPath());
        Kiln.TestKit.LateCalls.LateCall(mod, () =>
        {
            Assert.False(PlacedTexts.Ask(Player, A, options: new() { Range = 0 }).Ok);
            Assert.False(PlacedTexts.Set(A, null!).Ok);
            Assert.Null(PlacedTexts.Get(A, null!));
        }, () => _store.Records.Count, Kiln.TestKit.LateCallShapes.NullUnderFlow);
    }


    [Fact]
    public void A_refused_window_asks_its_mod_only_once_and_sends_no_private_reason()
    {
        Mod();
        var asked = 0;
        var options = new TextWriteOptions { MayWrite = _ => ++asked > 1 };
        Assert.False(PlacedTextRules.Ask(Player, A, "text", options, "m").Ok);
        Assert.Equal(1, asked);
        Assert.Equal(TextTexts.NotAllowed.For("de"), Assert.Single(_game.Answers).Text);
        PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m");
        _game.Changing = e => { e.Reason = "private details"; e.Cancel(); };
        Assert.False(PlacedTextRules.Written(Player, new(_game.Windows.Single().Ask.Token, "x")).Ok);
        Assert.Equal(TextTexts.Canceled.For("de"), _game.Answers.Last().Text);
    }

    [Fact]
    public void The_server_and_client_accept_sizes_the_surface_and_message_can_hold()
    {
        var p = Board() with { Width = 125, Height = 110, At = new(101, 0, 0), LetterSize = 120,
            DepthBias = 1.5f, Lines = 1200, SeenFrom = 0.75f };
        Lower(Prop(null, p));
        Assert.True(TextStyleRow.Of(1, p).Sound);
        Assert.True(TextStyleRow.Of(1, p with { SeenFrom = 12500 }).Sound);
        Assert.False((TextStyleRow.Of(1, p) with { At = new(float.MaxValue, 0, 0) }).Sound);
        var w = new NetWriter();
        var ask = new TextAsk(1, "Sign", "", p.MaxLetters, p.Lines);
        TextAsk.Encode(ask, w);
        var r = new NetReader(w.WrittenSpan);
        Assert.Equal(ask, TextAsk.Decode(ref r));
    }

    // ---- tags ----

    [Fact]
    public void Tags_are_kept_as_typed_do_not_count_and_a_read_gives_the_text_without_them()
    {
        Mod(Board(letters: 6));
        const string typed = "[center][b]Menu[/b]\n[color=#aa3311]x[/color]";
        Assert.True(Write(A, typed).Ok);
        Assert.Equal(typed, PlacedTextRules.Get(A, "text"));
        Assert.Equal("Menu\nx", PlacedTextRules.GetPlain(A, "text"));
        Assert.Equal("Menu\nx", Assert.Single(PlacedTextRules.All()).Plain);
        Assert.Equal("Menu\nx", _game.Posted.OfType<PlacedTextChangingEvent>().Single().Plain);
        Ticks();
        var changed = _game.Posted.OfType<PlacedTextChangedEvent>().Single();
        Assert.Equal((typed, "Menu\nx"), (changed.Text, changed.Plain));
        Assert.Equal(typed, _screens.Texts.Single());
        Restart();
        Mod(Board(letters: 6));
        Ticks();
        Assert.Equal(typed, PlacedTextRules.Get(A, "text"));
    }

    [Theory]
    [InlineData("[b]abcdefgh[/b]", 5, "[b]abcde[/b]")]                          // cut inside a tag: still closed
    [InlineData("[center]ab[color=#AA3311]cdefgh", 40, "[center]ab[color=#AA3311]cdefgh")] // not closed: letters, as typed
    [InlineData("[right]ab [i]cd[/i]", 3, "[right]ab")]
    [InlineData("[b][/b]", 5, "")]                                             // nothing to read
    [InlineData("[center]", 5, "")]
    [InlineData("[b] [/b]\n[i][/i]", 5, "")]
    [InlineData("[left]a\n[right]b", 5, "[left]a\n[right]b")]
    [InlineData("a\u0301\u0301\u0301\u0301\u0301\u0301\u0301\u0301[b]\u0301\u0301[/b]b", 30, "\u00e1\u0301\u0301\u0301\u0301\u0301\u0301\u0301[b]\u0301[/b]b")] // no tower of marks by way of tags
    public void Limits_count_what_is_read_and_close_what_they_cut(string text, int letters, string kept) =>
        Assert.Equal(kept, PlainText.Of(text, letters, 3, marks: true));

    [Fact]
    public void A_long_text_of_tags_stays_within_its_length_and_cleaning_twice_changes_nothing()
    {
        foreach (var piece in new[] { "[b]", "[b]x[/b]", "[color=#aa3311]x[/color]", "[b][i][color=#aa3311]x[/color][/i][/b]\n", "[", "[b]a[i]b[/b]c[/i]" })
        {
            var hostile = string.Concat(Enumerable.Repeat(piece, 60_000 / piece.Length));
            var kept = PlainText.Of(hostile, 80, 3, marks: true);
            Assert.True(PlainText.Letters(kept) <= PlainText.WithTags(80), piece);
            Assert.True(PlainText.Letters(TextMarks.Read(kept).Plain) <= 80, piece);
            Assert.Equal(kept, PlainText.Of(kept, 80, 3, marks: true));
        }
        Assert.Equal(16000, PlainText.WithTags(16000));
        var random = new Random(3);
        string[] parts = ["[b]", "[/b]", "[i]", "[/i]", "[color=#aa3311]", "[/color]", "[center]", "[", "b]", "a", "bc ", " ", "\n", "\u0301", "\u200b", "\U0001f600"];
        for (var n = 0; n < 20000; n++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 30)).Select(_ => parts[random.Next(parts.Length)]));
            int letters = random.Next(1, 20), lines = random.Next(1, 4);
            var kept = PlainText.Of(text, letters, lines, marks: true);
            Assert.Equal(kept, PlainText.Of(kept, letters, lines, marks: true));
            var read = TextMarks.Read(kept);
            Assert.True(read.Letters.Length <= letters && read.Aligns.Length <= lines, text);
        }
    }

    [Fact]
    public void A_place_without_formatting_takes_tags_as_letters()
    {
        Mod(Board(letters: 8) with { Formatting = false });
        Write(A, "[b]abc[/b]");
        Assert.Equal("[b]abc[/", PlacedTextRules.Get(A, "text"));
        Assert.Equal("[b]abc[/", PlacedTextRules.GetPlain(A, "text"));
        Assert.False(_screens.Styles.Values.Single().Drawn.Marks);
        PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m");
        Assert.False(_game.Windows.Single().Ask.Style!.Marks);
    }

    [Fact]
    public void Undo_brings_a_text_back_with_its_tags()
    {
        Mod();
        Write(A, "[b]Smithy[/b]");
        var values = PropValues.Capture(A);
        Write(A, "other");
        PropValues.Apply(A, values, Player);
        Ticks();
        Assert.Equal("[b]Smithy[/b]", PlacedTextRules.Get(A, "text"));
    }

    [Theory]
    [InlineData(0.45f, null, "#2a1a10")]
    [InlineData(0.8f, null, "#2a1a10")]
    [InlineData(0.15f, null, "#e8dcc0")]     // light letters on a dark board
    [InlineData(0.15f, "#101010", "#101010")]  // the author's own stays
    public void Paint_that_nobody_named_can_be_read_on_its_surface(float surface, string? color, string paint)
    {
        var p = Board() with { SurfaceBrightness = surface, Color = color };
        Assert.Equal(paint, p.Paint);
        Assert.Equal(PlacedTextColor.Parse(paint), TextStyleRow.Of(1, p).Drawn.Paint);
    }

    [Fact]
    public void Letters_stay_readable_at_night_unless_the_author_says_otherwise()
    {
        Assert.Equal(0.35f, TextStyleRow.Of(1, Board()).Drawn.Night);
        Assert.Equal(0, TextStyleRow.Of(1, Board() with { NightBrightness = 0 }).Drawn.Night);
        Assert.Equal("texts[0].nightBrightness", Field(Prop(null, Board() with { NightBrightness = 1.5f })));
        Assert.False((TextStyleRow.Of(1, Board()) with { Night = float.NaN }).Sound);
        Assert.Equal((true, 0.35f), ((bool)Lower(Prop(null, Board()))["texts"]![0]!["formatting"]!, (float)Lower(Prop(null, Board()))["texts"]![0]!["nightBrightness"]!));
    }

    [Fact]
    public void The_window_learns_what_it_writes_on_whatever_follows_the_message()
    {
        var ask = new TextAsk(1, "Sign", "[b]a[/b]", 40, 2, TextStyleRow.Of(0, Board() with { Formatting = false, NightBrightness = 0.4f }));
        for (var zeros = 0; zeros < 4; zeros++)
            foreach (var m in new[] { ask, ask with { Style = null } })
            {
                var w = new NetWriter();
                TextAsk.Encode(m, w);
                var r = new NetReader([.. w.WrittenSpan, .. new byte[zeros]]);
                Assert.Equal(m, TextAsk.Decode(ref r));
                Assert.Equal(zeros, r.Remaining);
            }
        var bad = new NetWriter();
        TextAsk.Encode(ask with { Style = ask.Style! with { Width = float.NaN } }, bad);
        var read = new NetReader(bad.WrittenSpan);
        Assert.Null(TextAsk.Decode(ref read).Style);  // the window opens without its picture of the sign
        var size = new NetWriter();
        TextStyleRow.Write(ask.Style!, size);
        Assert.True(size.WrittenSpan.Length <= TextStyleRow.Bytes);
    }

    [Fact]
    public void The_last_player_to_confirm_wins_and_the_first_sees_the_same_sign()
    {
        Mod();
        var second = new EntityId(4);
        PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m");
        PlacedTextRules.Ask(second, A, "text", TextWriteOptions.Default, "m");
        Assert.True(PlacedTextRules.Written(Player, new(_game.Windows[0].Ask.Token, "first")).Ok);
        Assert.True(PlacedTextRules.Written(second, new(_game.Windows[1].Ask.Token, "second")).Ok);
        Assert.Equal(["second"], _screens.Texts);
        Assert.Equal(2, _game.Answers.Count);
    }

    [Fact]
    public void Shrinking_a_block_preserves_hidden_places_and_the_uncut_record()
    {
        Mod(Board(), Board("back"));
        Write(A, "front words");
        Write(A, "back words", "back");
        Mod(Board(letters: 5));
        Ticks();
        Assert.Equal(["front"], _screens.Texts);
        Restart();
        Mod(Board(), Board("back"));
        Ticks();
        Assert.Equal(["back words", "front words"], _screens.Texts.Order());
    }

    [Fact]
    public void A_paste_targets_its_new_prop_and_unknown_values_round_trip()
    {
        Mod();
        var prop = new SchematicProp(Sign, "Sign", Vector3.One, Quaternion.Identity, SignItem)
        {
            Values = """{"other:mod":{"code":[1,true,"x"]},"kiln:texts":{"text":"copied","unknown":"?"}}""",
        };
        using var file = new MemoryStream();
        new Schematic(1, 1, 1, [Voxel.Air], [prop]).Write(file);
        file.Position = 0;
        var back = Schematic.Read(file).Props.Single();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(prop.Values), JsonNode.Parse(back.Values!)));
        PropValues.Apply(A, back.Values, Player, Grave, new(1, 2, 3));
        PropValues.Apply(B, back.Values, Player, Sign, new(4, 2, 3));
        Ticks();
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Equal("copied", PlacedTextRules.Get(B, "text"));
    }


    // ---- the block ----

    private static ModBlocks Blocks(string id) => new(id, 1) { ManifestClients = "kiln" };
    private static PropBlock Prop(InteractBlock? use, params TextPlace[] places) => new()
    {
        Name = "Sign", Visual = new VisualBlock { Like = "Prop_Decoration_Comfort1_T0_Table_Medium" }, OnInteract = use is null ? null : (PartRef<InteractBlock>)use, Texts = places,
    };
    private static JsonObject Lower(PropBlock b) => Compiler.Lower(Blocks("m"), "sign", b).Low.Json;
    private static string Field(PropBlock b) => Assert.Throws<BlockError>(() => Lower(b)).Field ?? "";

    [Fact]
    public void A_block_with_a_text_place_lowers_with_the_hand_on_it()
    {
        var j = Lower(Prop(new InteractBlock { Prompt = "Write", Write = "text" }, Board()));
        Assert.Equal("text", (string?)j["interact"]!["write"]);
        Assert.Equal("text", (string?)j["texts"]![0]!["name"]);
        var t = Assert.Single(j["templates"]!.AsArray())!.AsObject();
        Assert.Equal(InteractPlay.Toggle.Id.ToString(), t["fields"]!["InteractionOfferRuntime.defaultSequence"]!.ToString());
        Assert.Contains("InteractionOfferRuntime", t["addComponents"]!.AsArray().Select(n => (string?)n));
    }

    [Fact]
    public void What_is_wrong_is_refused_by_field()
    {
        Assert.Equal("onInteract.write", Field(Prop(new InteractBlock { Write = "text" })));
        Assert.Equal("onInteract.write", Field(Prop(new InteractBlock { Write = "back" }, Board())));
        Assert.Equal("onInteract.write", Field(Prop(new InteractBlock { Write = "text", Toggle = new ToggleBlock() }, Board())));
        Assert.Equal("texts[0].width", Field(Prop(null, Board() with { Width = 0 })));
        Assert.Equal("texts[0].at", Field(Prop(null, Board() with { At = new(float.NaN, 0, 0) })));
        Assert.Equal("texts[0].up", Field(Prop(null, Board() with { Up = Vector3.UnitZ })));
        Assert.Equal("texts[0].color", Field(Prop(null, Board() with { Color = "brown" })));
        Assert.Equal("texts[1].name", Field(Prop(null, Board(), Board())));
        Assert.Equal("texts[0].name", Field(Prop(null, Board("Front Side"))));
        Assert.Equal("texts[0].maxLetters", Field(Prop(null, Board(letters: 16001))));
        Lower(Prop(null, Board(letters: 5000) with { SeenFrom = 300 }));  // more than was tried: a warning, no refusal
    }

    [Fact]
    public void The_json_form_is_the_record()
    {
        var b = BlockJson.Parse<PropBlock>("""
            { "name": "Sign", "visual": { "model": "sign.gltf" }, "onInteract": { "prompt": "Write", "write": "front" },
              "texts": [ { "name": "front", "at": [0, 1.2, 0.04], "width": 0.9, "height": 0.4, "font": "gameBold", "color": "#402010", "align": "left",
                           "lines": 2, "maxLetters": 40, "writers": "everyone" } ] }
            """);
        var p = Assert.Single(b.Texts!);
        Assert.Equal(("front", new Vector3(0, 1.2f, 0.04f), 0.9f, UiFont.GameBold, TextAlign.Left, 40, TextWriters.Everyone),
            (p.Name, p.At, p.Width, p.Font, p.Align, p.MaxLetters, p.Writers));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => BlockJson.Parse<PropBlock>("""{ "name": "S", "texts": [ { "width": 1, "height": 1 } ] }"""));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => BlockJson.Parse<PropBlock>("""{ "name": "S", "texts": [ { "at": [0,0,0], "width": 1, "height": 1, "text": "fixed" } ] }"""));
    }

    // ---- set, read, clear ----

    [Fact]
    public void A_text_is_set_kept_shown_and_told()
    {
        Mod();
        var r = PlacedTextRules.Set(A, "text", "Smithy\nopen", Player);
        Assert.Equal((PlacedTextOutcome.Done, "Smithy\nopen", true), (r.Outcome, r.Text, r.Kept));
        Assert.Equal("Smithy\nopen", PlacedTextRules.Get(A, "text"));
        Assert.Null(PlacedTextRules.Get(B, "text"));
        Assert.Equal(["Smithy\nopen"], _screens.Texts);
        var before = Assert.IsType<PlacedTextChangingEvent>(Assert.Single(_game.Posted));
        Assert.Equal((A, Player, "text", "", "Smithy\nopen"), (before.Entity, before.Player, before.Place, before.Old, before.Text));
        Ticks();
        var after = Assert.IsType<PlacedTextChangedEvent>(_game.Posted[1]);
        Assert.Equal((A, Player, "", "Smithy\nopen"), (after.Entity, after.Player, after.Old, after.Text));
        Assert.Equal([new PlacedText(A, "text", "Smithy\nopen", "Smithy\nopen")], PlacedTextRules.All());

        Assert.Equal(PlacedTextOutcome.Done, Write(A, null).Outcome);
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Empty(_screens.Rows);
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void The_same_text_again_asks_nobody()
    {
        Mod();
        Write(A, "x");
        Ticks();
        _game.Posted.Clear();
        Assert.True(Write(A, " x ").Ok);
        Ticks();
        Assert.Empty(_game.Posted);
    }

    [Fact]
    public void A_mod_can_refuse_or_change_it()
    {
        Mod(Board(letters: 10));
        _game.Changing = e => { e.Cancel(); e.Reason = "no swearing"; };
        var no = Write(A, "damn");
        Assert.Equal((PlacedTextOutcome.Canceled, "no swearing"), (no.Outcome, no.Message));
        Assert.Null(PlacedTextRules.Get(A, "text"));
        _game.Changing = e => e.Text = "****\u202e and much more";
        Assert.Equal("**** and m", Write(A, "damn").Text);  // its text goes through the same rules
    }

    [Fact]
    public void Where_there_is_no_place_nothing_is_written()
    {
        Mod();
        Assert.Equal(PlacedTextOutcome.NoPlace, Write(Table, "x").Outcome);
        Assert.Equal(PlacedTextOutcome.NoPlace, Write(A, "x", "back").Outcome);
        Assert.Equal(PlacedTextOutcome.Gone, Write(new(999), "x").Outcome);
        _game.Running = false;
        Assert.Equal(PlacedTextOutcome.NoWorld, Write(A, "x").Outcome);
        Assert.Empty(_store.Records);
    }

    [Fact]
    public void A_world_that_keeps_nothing_says_so()
    {
        Mod();
        _store.Keeps = false;
        var r = Write(A, "x");
        Assert.Equal((PlacedTextOutcome.Done, false), (r.Outcome, r.Kept));
        Assert.Contains("until the world closes", r.Message);
    }

    // ---- the thing's life ----

    [Fact]
    public void A_demolished_sign_takes_its_text_along_and_a_new_one_with_its_id_has_none()
    {
        Mod();
        Write(A, "old");
        _game.Lives[A.Value] = 2;
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Empty(_screens.Rows);
        Write(B, "x");
        _game.Things.Remove(B.Value);
        Ticks(2);
        Assert.Empty(_screens.Rows);
    }

    [Fact]
    public void A_sign_that_moves_takes_its_text_with_it()
    {
        Mod();
        Write(A, "x");
        _game.Things[A.Value] = (Sign, SignItem, At(7, 7, 7));
        Ticks(2);
        Assert.Equal(new WorldPosition(7, 7, 7), Assert.Single(_screens.Rows).Value.Pose.Position);
    }

    [Fact]
    public void After_a_restart_it_says_what_it_said()
    {
        Mod(Board(), Board("back"));
        Write(A, "front");
        Write(A, "behind", "back");
        Restart();
        Assert.Empty(_screens.Rows);    // its mod is not there yet
        Mod(Board(), Board("back"));
        Ticks();
        Assert.Equal(["behind", "front"], _screens.Texts.Order());
        Assert.Empty(_game.Posted);  // nobody changed anything
    }

    [Fact]
    public void A_mod_that_goes_leaves_no_text_on_a_screen_and_all_of_it_in_the_save()
    {
        Mod();
        Write(A, "x");
        var kept = _store.Records[A.Value];
        PlacedTextRules.Forget("m");
        Ticks();
        Assert.Empty(_screens.Rows);
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Equal(kept, _store.Records[A.Value]);
        Mod(Board(letters: 80));  // a hot reload, or an update of the mod
        Ticks();
        Assert.Equal(["x"], _screens.Texts);
    }

    [Fact]
    public void Two_mods_do_not_touch_each_other()
    {
        Mod();
        PlacedTextRules.SetKind("n", Grave, GraveItem, "grave", [Board(letters: 5)]);
        _game.Things[B.Value] = (Grave, GraveItem, At(4, 2, 3));
        Write(A, "sign text");
        Assert.Equal("grave", Write(B, "grave text").Text);
        PlacedTextRules.Forget("n");
        Ticks();
        Assert.Equal(["sign text"], _screens.Texts);
    }

    [Fact]
    public void Another_world_starts_with_nothing_of_the_last()
    {
        Mod();
        Write(A, "first world");
        _store.Records.Clear();
        _game.Session = 2;
        Ticks();
        Assert.Null(PlacedTextRules.Get(A, "text"));
        Assert.Empty(_screens.Rows);
        Write(A, "second");
        Assert.Equal(["second"], _screens.Texts);
    }

    [Fact]
    public void A_record_that_waits_is_taken_up_by_the_sign_that_stands_there()
    {
        Mod();
        _store.Wait.Add(new ServiceEntityData.Replay(EntityId.None, Guid.NewGuid(), new(1, 2, 3), """{"mod":"m","item":"0000004d","texts":{"text":"found"}}""", null));
        _store.Wait.Add(new ServiceEntityData.Replay(EntityId.None, Guid.NewGuid(), new(50, 2, 3), """{"mod":"m","item":"0000004d","texts":{"text":"elsewhere"}}""", null));
        Ticks(20);
        Assert.Equal("found", PlacedTextRules.Get(A, "text"));
        Assert.Single(_store.Wait);
    }

    [Fact]
    public void A_damaged_record_harms_nothing_and_stays()
    {
        Mod();
        PlacedTextRules.Load(A, "{ not json");
        PlacedTextRules.Load(B, """{"mod":"m","texts":{"text":[1]}}""");
        Assert.Empty(_screens.Rows);
        Assert.Equal(2, _game.Lines.Count);
        PlacedTextRules.Load(A, """{"mod":"m","item":"0000004d","texts":{"text":"a\u202eb\u0007"}}""");
        Assert.Equal(["ab"], _screens.Texts);  // a save is a file somebody can edit
    }

    // ---- copies and undo ----

    [Fact]
    public void A_copy_brings_the_text_along_through_the_mods()
    {
        Mod(Board(), Board("back"));
        Write(A, "one");
        Write(A, "two", "back");
        Assert.True(PlacedTextRules.CopyTo(A, B, Player).Ok);
        Assert.Equal(("one", "two"), (PlacedTextRules.Get(B, "text"), PlacedTextRules.Get(B, "back")));
        Assert.Equal(PlacedTextOutcome.NoPlace, PlacedTextRules.CopyTo(A, Table, Player).Outcome);
        Assert.Contains(_game.Posted.OfType<PlacedTextChangingEvent>(), e => e.Entity == B && e.Player == Player);
    }

    [Fact]
    public void A_schematic_takes_texts_along_and_waits_for_the_new_thing()
    {
        Mod();
        Write(A, "copied");
        var values = PropValues.Capture(A);
        Assert.Equal("""{"kiln:texts":{"text":"copied"}}""", values);
        Assert.Null(PropValues.Capture(B));
        var late = new EntityId(200);
        PropValues.Apply(late, values, Player);
        Ticks(3);
        _game.Things[late.Value] = (Sign, SignItem, At(20, 0, 0));
        Ticks();
        Assert.Equal("copied", PlacedTextRules.Get(late, "text"));
        PropValues.Apply(B, "{ damaged", Player);
        PropValues.Apply(B, """{"other:kind":1,"kiln:texts":5}""", Player);
        Ticks();
        Assert.Null(PlacedTextRules.Get(B, "text"));
    }

    [Fact]
    public void A_schematic_file_keeps_them_and_one_without_is_as_before()
    {
        var plain = new SchematicProp(Sign, "Sign", Vector3.One, Quaternion.Identity, 0);
        var with = plain with { Values = """{"kiln:texts":{"text":"Grüße"}}""" };
        static Schematic Of(SchematicProp p) => new(1, 1, 1, [Voxel.Air], [p]);
        using var file = new MemoryStream();
        Of(with).Write(file);
        file.Position = 0;
        var back = Schematic.Read(file);
        Assert.Equal("Grüße", (string?)JsonNode.Parse(back.Props[0].Values!)!["kiln:texts"]!["text"]);
        Assert.NotNull(back.Rotated(1).Props[0].Values);
        Assert.NotEqual(Of(plain).Hash, Of(with).Hash);
        using var bare = new MemoryStream();
        Of(plain).Write(bare);
        Assert.DoesNotContain("values", System.Text.Encoding.UTF8.GetString(bare.ToArray()));
    }

    [Fact]
    public void Undo_gives_the_sign_its_text_back_and_redo_takes_it()
    {
        Mod();
        Write(A, "kept");
        var patch = PlacedTextHistory.Removing(A)!;
        Assert.Null(PlacedTextHistory.Removing(B));
        _game.Things.Remove(A.Value);
        Ticks(2);
        var again = new EntityId(150);
        _game.Things[again.Value] = (Sign, SignItem, At(1, 2, 3));
        _game.Posted.Clear();
        _game.Changing = _ => Assert.Fail("undo asks no mod");
        patch.Reverse(again, fresh: true);
        Assert.Equal("kept", PlacedTextRules.Get(again, "text"));
        Assert.Contains("kept", _store.Records[again.Value]);
        Ticks();
        Assert.Equal("kept", Assert.IsType<PlacedTextChangedEvent>(Assert.Single(_game.Posted)).Text);
    }

    // ---- typing ----

    [Fact]
    public void The_window_opens_with_the_text_and_takes_what_was_typed()
    {
        Mod(Board(letters: 12, lines: 1));
        Write(A, "old");
        Assert.Equal(PlacedTextOutcome.Done, PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, "m").Outcome);
        var ask = Assert.Single(_game.Windows).Ask;
        Assert.Equal(("Schild", "old", 12, 1), (ask.Title, ask.Text, ask.Letters, ask.Lines));
        var r = PlacedTextRules.Written(Player, new(ask.Token, "new\nand far too long"));
        Assert.Equal("new and far", r.Text);
        Assert.Equal(new TextAnswer(ask.Token, true, ""), _game.Answers.Single());
        Assert.Equal(PlacedTextOutcome.Gone, PlacedTextRules.Written(Player, new(ask.Token, "again")).Outcome);  // one window, one text
    }

    [Fact]
    public void Who_may_not_build_there_reads_why_and_writes_nothing()
    {
        Mod();
        _game.Builds = false;
        Assert.Equal(PlacedTextOutcome.NotAllowed, PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, null).Outcome);
        Assert.Empty(_game.Windows);
        Assert.Equal(TextTexts.NotAllowed.For("de"), _game.Answers.Single().Text);
        _game.Builds = null;  // it cannot be told: no
        Assert.Equal(PlacedTextOutcome.NotAllowed, PlacedTextRules.CanWrite(Player, A, "text", TextWriteOptions.Default).Outcome);
        Mod(Board() with { Writers = TextWriters.Everyone });
        Assert.Equal(PlacedTextOutcome.Done, PlacedTextRules.CanWrite(Player, A, "text", TextWriteOptions.Default).Outcome);
    }

    [Fact]
    public void It_is_checked_again_when_the_text_comes()
    {
        Mod();
        uint Open() { _game.Windows.Clear(); PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, null); return _game.Windows.Single().Ask.Token; }
        var token = Open();
        _game.Builds = false;
        Assert.Equal(PlacedTextOutcome.NotAllowed, PlacedTextRules.Written(Player, new(token, "x")).Outcome);
        _game.Builds = true;
        _game.Walker = new(100, 0, 0);
        Assert.Equal(PlacedTextOutcome.TooFar, PlacedTextRules.Written(Player, new(token, "x")).Outcome);
        _game.Walker = new(1, 0, 1);
        Assert.Equal(PlacedTextOutcome.Gone, PlacedTextRules.Written(Player, new(token + 1, "x")).Outcome);     // a made-up token
        Assert.Equal(PlacedTextOutcome.Gone, PlacedTextRules.Written(new(4), new(token, "x")).Outcome);          // another player's
        Assert.True(PlacedTextRules.Written(Player, new(token, "x")).Ok);
        token = Open();
        _game.Lives[A.Value] = 5;
        Assert.Equal(PlacedTextOutcome.Gone, PlacedTextRules.Written(Player, new(token, "y")).Outcome);          // another sign has its id
        token = Open();
        _game.NowMs += (long)PlacedTextRules.WindowLife.TotalMilliseconds + 1;
        Assert.Equal(PlacedTextOutcome.Gone, PlacedTextRules.Written(Player, new(token, "y")).Outcome);
    }

    [Fact]
    public void A_mods_own_rule_counts_twice_and_dies_with_the_mod()
    {
        Mod();
        _game.Builds = false;
        var asked = 0;
        var options = new TextWriteOptions { MayWrite = _ => { asked++; return true; }, Title = "Grave" };
        PlacedTextRules.Ask(Player, A, "text", options, "n");
        var token = _game.Windows.Single().Ask.Token;
        Assert.Equal("Grave", _game.Windows.Single().Ask.Title);
        var opened = asked;
        Assert.True(PlacedTextRules.Written(Player, new(token, "x")).Ok);
        Assert.True(asked > opened);
        PlacedTextRules.Ask(Player, A, "text", options, "n");
        PlacedTextRules.Forget("n");
        asked = 0;
        Assert.Equal(PlacedTextOutcome.Gone, PlacedTextRules.Written(Player, new(_game.Windows[^1].Ask.Token, "y")).Outcome);
        Assert.Equal(0, asked);
        Assert.Equal(PlacedTextOutcome.NotAllowed, PlacedTextRules.Ask(Player, A, "text", new() { MayWrite = _ => throw new InvalidOperationException("x") }, "n").Outcome);
    }

    [Fact]
    public void A_player_without_kiln_is_told_in_the_chat()
    {
        Mod();
        _game.Kiln = false;
        Assert.Equal(PlacedTextOutcome.NoWindow, PlacedTextRules.Ask(Player, A, "text", TextWriteOptions.Default, null).Outcome);
        Assert.Equal(TextTexts.NeedsKiln.For("de"), Assert.Single(_game.Told));
    }

    [Fact]
    public void The_window_keeps_what_was_typed_until_the_server_took_it()
    {
        TextWindow.Show(new(5, "Sign", "old", 20, 2));
        if (TextWindow.State.Ask is null) return;  // no overlay in this process: Show opens nothing
        TextWindow.TypeForTests("new");
        TextWrite? sent = null;
        TextWindow.Confirm(m => { sent = m; return true; }, 0);
        Assert.Equal(new TextWrite(5, "new"), sent);
        TextWindow.Answered(new(5, false, "too far"));
        Assert.Equal(("new", "too far", false), (TextWindow.State.Text, TextWindow.State.Told, TextWindow.State.Waiting));
        TextWindow.Confirm(_ => true, 0);
        TextWindow.Expire(TextWindow.AnswerWaitMs + 1);
        Assert.False(TextWindow.State.Waiting);
        TextWindow.Answered(new(5, true, ""));
        Assert.Null(TextWindow.State.Ask);
    }

    [Fact]
    public void The_window_counts_what_is_read_and_says_when_tags_are_too_many()
    {
        var ask = new TextAsk(1, "Sign", "", 5, 2, TextStyleRow.Of(0, Board(letters: 5)));
        Assert.Equal(("5 of 5 letters", false), Counted("[center][b]a[/b]bcde"));
        Assert.True(Counted("[b]abcdef[/b]").Over);
        Assert.Equal((TextTexts.TooManyTags.ToString(), true), Counted(string.Concat(Enumerable.Repeat("[b][/b]", 60)) + "a"));
        ask = ask with { Style = null };
        Assert.True(Counted("[b]a[/b]").Over);  // letters like any other
        Assert.True(TextEditor.Most(ask) < TextEditor.Most(ask with { Style = TextStyleRow.Of(0, Board()) }));
        (string, bool Over) Counted(string text)
        {
            var (words, over) = TextEditor.Count(text, ask);
            return (words, over);
        }
    }

    [Fact]
    public void A_button_hands_the_field_its_text_and_mark_back()
    {
        var editor = new TextEditor(new(1, "Sign", "", 80, 3, TextStyleRow.Of(0, Board())));
        var text = "caf\u00e9 \U0001f600 x";
        editor.Apply(ref text, TextMarks.Toggle(text, 0, 4, italic: false));
        Assert.Equal(("[b]caf\u00e9[/b] \U0001f600 x", (3, 7)), (text, editor.Marked));
        Assert.Equal(8, TextEditor.Bytes(text, 7));
        for (var i = 0; i <= text.Length; i++)
            if (i == text.Length || !char.IsLowSurrogate(text[i])) Assert.Equal(i, TextEditor.Characters(text, TextEditor.Bytes(text, i)));
        Assert.Equal(TextEditor.Bytes(text, text.Length), TextEditor.Bytes(text, int.MaxValue));
    }

    [Theory]
    [InlineData(18, 1, 1280, 800, 3)]
    [InlineData(18, 1, 1920, 1080, 12)]
    [InlineData(36, 2, 3840, 2160, 12)]
    [InlineData(25.2f, 1, 1280, 800, 3)]   // text size 1.4
    [InlineData(18, 1, 1280, 800, 60)]     // more lines than the screen has room for
    public void The_window_opens_with_room_for_the_signs_lines_and_inside_the_screen(float em, float scale, float width, float height, int lines)
    {
        var wanted = (TextEditor.Rows(lines) + 1) * em + em * 14;
        var (w, h) = TextWindow.SizeFor(em, wanted, scale, width, height);
        Assert.True(w * scale <= width && h * scale <= height);
        Assert.True(h * scale >= MathF.Min(wanted, height * 0.9f) - scale);
        Assert.True(w * scale >= MathF.Min(em * 50, width * 0.94f) - scale);
    }

    [Fact]
    public void Every_line_is_there_in_every_language()
    {
        foreach (var text in TextTexts.All)
            foreach (var language in new[] { "en", "de", "fr", "es", "pt", "it", "pl", "ru", "ja", "ko", "zh", "zh-tw", "uk", "tr", "th" })
            {
                Assert.NotEmpty(text.For(language));
                if (language != "en") Assert.NotEqual(text.For("en"), text.For(language));
            }
    }

    // ---- plain letters ----

    [Theory]
    [InlineData("Grüße 你好 สวัสดี Привет مرحبا 🐻", "Grüße 你好 สวัสดี Привет مرحبا 🐻")]
    [InlineData("a\u0000\u0007b\u202e\u200bc\ufeff", "abc")]
    [InlineData("<b>#red[[x]]</b> {0} %s", "<b>#red[[x]]</b> {0} %s")]
    [InlineData("  a   b  \r\n\r\n c \n\n\n", "a b\n\nc")]
    [InlineData("a\u2028b\tc", "a\nb c")]
    [InlineData("e\u0301", "é")]
    [InlineData("\ud800x\ue000\uffff", "x")]
    [InlineData("\n \u200b\n", "")]
    [InlineData(null, "")]
    public void Only_plain_letters_stay(string? typed, string kept) => Assert.Equal(kept, PlainText.Of(typed, 100, 4));

    [Fact]
    public void Letters_and_lines_are_counted_as_players_count_them()
    {
        Assert.Equal("🐻🐻", PlainText.Of("🐻🐻🐻", 2, 1));
        Assert.Equal("a\nb c", PlainText.Of("a\nb\nc", 10, 2));
        Assert.Equal("ab", PlainText.Of("ab ", 2, 1));
        Assert.True(PlainText.Of(new string('x', 5_000_000), 80, 3).Length == 80);
    }

    // ---- what the players' games get ----

    private sealed class Net : ITextNet
    {
        public readonly Dictionary<string, List<TextUpdate>> Got = [];
        public readonly List<TextUpdate> Own = [];
        public readonly HashSet<string> Full = [];
        public Action<object>? Join;
        public IReadOnlyList<object> Peers => [.. Got.Keys];
        public bool Ready(object peer) => Got.ContainsKey((string)peer);
        public bool Send(object peer, TextUpdate m)
        {
            if (Full.Contains((string)peer)) return false;
            Got[(string)peer].Add(Through(m));
            return true;
        }
        public void Local(TextUpdate m) => Own.Add(m);
        public Action<object>? Joined { set => Join = value; }

        private static TextUpdate Through(TextUpdate m)
        {
            var w = new NetWriter();
            TextUpdate.Encode(m, w);
            Assert.True(w.Length <= PlacedTextSync.PartBytes + 1024, $"{w.Length} bytes");
            var r = new NetReader(w.WrittenSpan);
            return TextUpdate.Decode(ref r);
        }
    }

    private static Dictionary<(uint, uint), string> Seen(IEnumerable<TextUpdate> updates)
    {
        var styles = new HashSet<uint>();
        var rows = new Dictionary<(uint, uint), string>();
        foreach (var u in updates)
        {
            if (u.Reset) { styles.Clear(); rows.Clear(); }
            foreach (var s in u.Styles) { Assert.True(s.Sound); styles.Add(s.Id); }
            foreach (var g in u.Gone) rows.Remove(g);
            foreach (var t in u.Rows)
            {
                Assert.True(t.Sound);
                Assert.Contains(t.Style, styles);  // no text before its place
                rows[(t.Entity, t.Style)] = t.Text;
            }
        }
        return rows;
    }

    [Fact]
    public void A_market_of_300_signs_goes_to_who_is_there_and_to_who_joins()
    {
        var net = new Net { Got = { ["early"] = [] } };
        var sync = new PlacedTextSync(net);
        PlacedTextRules.ResetForTests(_game, sync);
        Mod(Board(letters: 80, lines: 4));
        for (var i = 0u; i < 300; i++)
        {
            _game.Things[1000 + i] = (Sign, SignItem, At(i, 0, 0));
            Write(new(1000 + i), $"Stall {i}: fresh fish and bread every single day of the week");
        }
        Ticks(2);
        var early = Seen(net.Got["early"]);
        Assert.Equal(300, early.Count);
        net.Got["late"] = [];
        net.Join!("late");
        Ticks();
        Write(new(1299), "closed");
        Ticks(10);
        Assert.Equal(300, Seen(net.Got["late"]).Count);
        Assert.Equal("closed", Seen(net.Got["late"])[(1299, 1)]);
        Assert.Equal(Seen(net.Got["early"]), Seen(net.Got["late"]));
        Assert.Equal(Seen(net.Own), Seen(net.Got["early"]));
        var sent = net.Got["early"].Count;
        Ticks(100);
        Assert.Equal(sent, net.Got["early"].Count);  // nothing changed: nothing is sent
    }

    [Fact]
    public void A_player_whose_connection_is_full_gets_the_rest_later_and_one_who_left_nothing()
    {
        var net = new Net();
        var sync = new PlacedTextSync(net);
        PlacedTextRules.ResetForTests(_game, sync);
        Mod();
        Write(A, "x");
        Ticks();
        net.Got["slow"] = [];
        net.Full.Add("slow");
        net.Join!("slow");
        Ticks(20);
        Assert.Empty(net.Got["slow"]);
        net.Full.Clear();
        Ticks();
        Assert.Equal(["x"], Seen(net.Got["slow"]).Values);
        net.Got["gone"] = [];
        net.Join!("gone");
        net.Got.Remove("gone");
        Ticks(3);
    }

    [Fact]
    public void Before_a_text_place_exists_a_joining_player_gets_no_message()
    {
        var net = new Net { Got = { ["p"] = [] } };
        var sync = new PlacedTextSync(net);
        net.Join!("p");
        sync.Step();
        Assert.Empty(net.Got["p"]);
        Assert.Empty(net.Own);
    }

    [Fact]
    public void A_change_during_join_survives_the_first_reset()
    {
        var net = new Net();
        var sync = new PlacedTextSync(net);
        PlacedTextRules.ResetForTests(_game, sync);
        Mod();
        Write(A, "old");
        Ticks();
        net.Got["new"] = [];
        net.Join!("new");
        Write(B, "during join");
        Ticks(3);
        Assert.Equal(Seen(net.Own), Seen(net.Got["new"]));
    }

    [Fact]
    public void A_full_connection_eventually_gets_changes_and_removals_too()
    {
        var net = new Net { Got = { ["slow"] = [] } };
        var sync = new PlacedTextSync(net);
        PlacedTextRules.ResetForTests(_game, sync);
        Mod();
        Write(A, "old");
        Ticks();
        net.Full.Add("slow");
        Write(A, "");
        Write(B, "during stall");
        Ticks(2);
        net.Full.Clear();
        Ticks(3);
        Assert.Equal(Seen(net.Own), Seen(net.Got["slow"]));
    }

    [Fact]
    public void A_large_market_keeps_each_copy_and_rechecks_every_sign()
    {
        Mod(Board(letters: 500));
        var words = new string('木', 500);
        for (uint i = 1000; i < 11000; i++)
        {
            _game.Things[i] = (Sign, SignItem, At(i, 0, 0));
            Assert.True(Write(new(i), words).Kept);
        }
        Assert.Equal(10000, _store.Records.Count);
        Assert.Equal(10000, _screens.Rows.Count);
        _game.Things.Remove(10999);
        Ticks(157);
        Assert.Equal(9999, _screens.Rows.Count);
    }

    [Fact]
    public void The_documented_hanging_sign_lowers_in_both_forms()
    {
        var b = BlockJson.Parse<PropBlock>("""
            { "name": "Hanging Sign", "visual": { "like": "Prop_Decoration_T4_Banner_Wall" }, "placement": { "on": "wall" },
              "recipe": { "needs": { "Material_T1_Twigs": 4 } },
              "texts": [ { "at": [0, 0.3, 0.04], "width": 0.8, "height": 0.35 } ],
              "onInteract": { "prompt": "Write", "write": "text" } }
            """);
        var j = Lower(b);
        var code = Lower(new PropBlock
        {
            Name = "Hanging Sign",
            Visual = new VisualBlock { Like = "Prop_Decoration_T4_Banner_Wall" },
            Placement = new PlacementBlock { On = Surface.Wall },
            Recipe = new RecipeBlock { Needs = { ["Material_T1_Twigs"] = 4 } },
            Texts = [new TextPlace { At = new Vector3(0, 0.3f, 0.04f), Width = 0.8f, Height = 0.35f }],
            OnInteract = new InteractBlock { Prompt = "Write", Write = "text" },
        });
        Assert.True(JsonNode.DeepEquals(code, j));
        Assert.Equal("text", (string?)j["interact"]!["write"]);
        Assert.Equal("text", (string?)j["texts"]![0]!["name"]);
    }


    // ---- on the player's game ----

    private sealed class Wall : ISurfaceTexts
    {
        public readonly Dictionary<ulong, SurfaceText> Texts = [];
        public void Set(SurfaceText text) => Texts[text.Key] = text;
        public void Remove(ulong key) => Texts.Remove(key);
        public void Clear() => Texts.Clear();
        public SurfaceTextStats Stats => default;
    }

    [Fact]
    public void The_rectangle_stands_on_the_board_and_reads_from_left_to_right()
    {
        // a sign turned a quarter about up, twice as large: its front looks along +x
        var pose = new TextPose(new(10, 5, 10), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), new(2));
        var t = PlacedTextView.Place(new(1, 1, pose, "x"), TextStyleRow.Of(1, Board()));
        Assert.True(Vector3.Distance(Vector3.UnitX, t.Facing) < 1e-5f);
        Assert.True(Vector3.Distance(Vector3.UnitY, t.Up) < 1e-5f);
        Assert.Equal((10.1, 7.0, 10.0), (Math.Round(t.Center.X, 4), Math.Round(t.Center.Y, 4), Math.Round(t.Center.Z, 4)));
        // who stands in front looks along -x; the game's axes are left-handed, so their right is up x forward
        Assert.True(Vector3.Distance(Vector3.Cross(Vector3.UnitY, -t.Facing), t.Right) < 1e-5f);
        Assert.Equal((2f, 2f), (MathF.Round(t.ScaleX, 4), MathF.Round(t.ScaleY, 4)));
    }

    [Fact]
    public void Another_servers_texts_do_not_stay()
    {
        var wall = new Wall();
        PlacedTextView.ResetForTests(wall);
        try
        {
            var style = TextStyleRow.Of(1, Board());
            PlacedTextView.Apply(new(false, [style], [], [new(100, 1, At(1, 2, 3), "x"), new(101, 1, At(1, 2, 3), "y"), new(102, 9, At(1, 2, 3), "no such place")]));
            Assert.Equal(["x", "y"], wall.Texts.Values.Select(t => t.Text).Order());
            PlacedTextView.Apply(new(false, [], [(100, 1)], []));
            Assert.Single(wall.Texts);
            PlacedTextView.World(7);
            Assert.Single(wall.Texts);
            PlacedTextView.World(8);
            Assert.Empty(wall.Texts);
            PlacedTextView.Apply(new(false, [style], [], [new(100, 1, At(1, 2, 3), "x")]));
            PlacedTextView.Left();
            Assert.Empty(wall.Texts);
            PlacedTextView.Apply(new(false, [style with { Width = float.NaN }], [], [new(100, 1, At(1, 2, 3), "x")]));
            Assert.Empty(wall.Texts);  // a server is not trusted either
        }
        finally { PlacedTextView.ResetForTests(); }
    }
}
