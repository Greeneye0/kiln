// SPDX-License-Identifier: MIT
// Text on placed things in the kit (since 1.0): Kiln.Blocks' own rules (PlacedTextRules) on the kit's world. Blocks with content
// cannot be made offline, so a test says which placed thing has which text places; and it is the player at the text window.
using System.Numerics;

namespace Kiln.TestKit;

internal sealed class PlacedTextsState
{
    internal readonly Dictionary<uint, Guid> Things = [];
    internal readonly List<FakeTextWindow> Windows = [];
    internal readonly Dictionary<uint, TextAsk> Open = [];
    internal readonly List<string> Told = [];
    internal bool MayBuild = true, HasKiln = true;
    internal TextAnswer? Answer;
}

internal sealed class PlacedTextsFake : IKitFake
{
    public string Service => PlacedTexts.Capability;  // no native service of its own

    public void Register() { }

    public void Start(KilnHarness harness) => PlacedTextRules.Use(new World(KitFakes.State<PlacedTextsState>(harness)));

    public void BeforeStep(KilnHarness harness, ulong step) { }

    public void End(KilnHarness harness) => PlacedTextRules.Use(null);

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow("Text on placed things (since 1.0)",
        CoverageKind.RecordingFake, [PlacedTexts.Capability],
        "Kiln.Blocks' own PlacedTexts code on the kit's world: KilnHarness.PlacedTexts.Place puts a thing with text places there, as a " +
        "block of a mod would have them; Set, Get, GetPlain, Clear, CopyTo, Ask, CanWrite and both events as in the game, kept with the harness's " +
        "saved data. Windows has the text windows that opened, Type is the player confirming one, MayBuild and HasKiln say what the " +
        "player may and has. Offline: the drawing, the messages to other players, and the block itself (a PropBlock needs kiln.content)"));

    private sealed class World(PlacedTextsState state) : ITextWorld
    {
        private readonly TextGame _game = new();

        public bool Running => _game.Running;
        public long Session => _game.Session;
        public bool Exists(EntityId entity) => _game.Exists(entity);
        public uint Incarnation(EntityId entity) => _game.Incarnation(entity);
        public Guid? Template(EntityId entity) => state.Things.TryGetValue(entity.Value, out var id) ? id : _game.Template(entity);
        public uint PlacedBy(EntityId entity) => _game.PlacedBy(entity);
        public TextPose? Pose(EntityId entity) => _game.Pose(entity)
            ?? (Kiln.World.Position(entity) is { } at ? new(at, Quaternion.Identity, Vector3.One) : null);
        public IReadOnlyList<(uint Item, EntityId Entity, WorldPosition At)> PlacedWith(IReadOnlySet<uint> items) => _game.PlacedWith(items);
        public WorldPosition? PlayerAt(EntityId player) => _game.PlayerAt(player);
        public bool? MayBuild(EntityId player, WorldPosition at) => state.MayBuild;
        public string? Language(EntityId player) => _game.Language(player);
        public string? ItemName(uint item, string? language) => _game.ItemName(item, language);
        public bool CanType(EntityId player) => state.HasKiln;

        public bool Ask(EntityId player, TextAsk ask)
        {
            state.Open[player.Value] = ask;
            state.Windows.Add(new(player, ask.Title, ask.Text, ask.Letters, ask.Lines, ask.Style?.Marks == true));
            return true;
        }

        public void Answer(EntityId player, TextAnswer answer)
        {
            state.Answer = answer;
            if (answer.Ok) state.Open.Remove(player.Value);
            else state.Told.Add(answer.Text);
        }

        public void Tell(EntityId player, string text)
        {
            state.Told.Add(text);
            _game.Tell(player, text);
        }

        public void Post(KilnEvent e) => _game.Post(e);
        public void Log(LogLevel level, string text) => _game.Log(level, text);
        public long NowMs => _game.NowMs;
    }
}
