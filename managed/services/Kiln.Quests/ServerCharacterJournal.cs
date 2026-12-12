// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using static Kiln.ServerCharacterCodec;
using static Kiln.ServerCharacterWire;

namespace Kiln;

// Journal and other knowledge share one serialized map. For a selective reset use the same
// transitive closure as Knowledge.ObjectsIn, including named queries behind progress counters.
// Applying a whole-map reset needs no catalog and therefore works even while the index warms up.
internal sealed class ServerCharacterJournal : IServerCharacterJournal
{
    private const KnowledgeCategory JournalIds = KnowledgeCategory.QuestReward | KnowledgeCategory.QuestStep;
    private const string BookKey = "book";

    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255", Justification = "Register a private bridge across the service dependency.")]
    internal static void Register()
    {
        ServerCharacterCodec.Journal = new ServerCharacterJournal();
        ServerCharacterParts.ResetWorld = ResetWorld;
    }

    public void Prepare() => _ = Knowledge.Categories;

    internal static void RequireJournal(KnowledgeCategoryReport report)
    {
        if (report.State is not (KnowledgeCategoryState.Ready or KnowledgeCategoryState.Partial))
            throw new NotSupportedException($"Journal index {report.State}: {report.Reason}");
        foreach (var name in new[] { "named queries", "journal quests" })
        {
            var source = report.Sources.FirstOrDefault(s => s.Name == name);
            if (source is not { Read: true, Entries: > 0 })
                throw new NotSupportedException($"Incomplete {name}: {source?.Detail ?? "missing source"}.");
        }
    }

    private static IReadOnlyList<KnowledgeObjectInfo> Objects(KnowledgeObjectKind kind)
    {
        var report = Knowledge.Categories;
        RequireJournal(report);
        var objects = Knowledge.Objects(kind);
        if (objects.Count != (kind == KnowledgeObjectKind.Player ? report.PlayerObjects : report.WorldObjects))
            throw new NotSupportedException("The knowledge registry changed or did not read completely.");
        return objects;
    }

    private static IEnumerable<uint> Mirror(NativeQuestInfo quest)
    {
        yield return quest.EntryId;
        yield return quest.Started;
        yield return quest.Active;
        yield return quest.Done;
        foreach (var step in quest.Steps)
        {
            yield return step.Visible;
            yield return step.Active;
            yield return step.Ready;
            yield return step.Done;
            yield return step.Count;
        }
    }

    private static HashSet<uint> Mirrors() =>
        NativeQuests.Mods.SelectMany(m => m.Quests).SelectMany(Mirror).Where(id => id != 0).ToHashSet();

    // Names supplied by content are used directly. Some game knowledge has no text, and step
    // titles can repeat. Such objects get a category/title and a stable discriminator rather than
    // an ordinal that could silently select a different object after a game update.
    private static string Label(KnowledgeObjectInfo entry)
    {
        if (entry.CatalogName is { Length: > 0 } catalog && !catalog.Contains("0x", StringComparison.OrdinalIgnoreCase))
            return catalog;
        if (entry.DisplayNameSource != DisplayNameSource.Derived) return entry.DisplayName;
        return entry.Category == KnowledgeCategory.Unknown ? "Knowledge" : entry.Category.ToString();
    }

    private static string Disambiguate(string name, uint id)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, id);
        return $"{name} [{Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 6))}]";
    }

    internal sealed class Index
    {
        private readonly Dictionary<string, KnowledgeObjectInfo> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<uint, string> _byId = [];
        internal readonly HashSet<uint> Quest = [];

        internal Index(IEnumerable<KnowledgeObjectInfo> objects, HashSet<uint> mirrors)
        {
            foreach (var group in objects.GroupBy(Label, StringComparer.Ordinal))
            {
                foreach (var entry in group)
                {
                    var name = group.Count() > 1 || (entry.DisplayNameSource == DisplayNameSource.Derived && entry.CatalogName == null)
                        ? Disambiguate(group.Key, entry.Id) : group.Key;
                    _byName.Add(name, entry);
                    _byId.Add(entry.Id, name);
                    if (entry.Is(JournalIds) || mirrors.Contains(entry.Id)) Quest.Add(entry.Id);
                }
            }
        }

        internal (JsonElement Quests, JsonElement Knowledge) Capture(IReadOnlyDictionary<uint, uint> entries, QuestBook? book)
        {
            var quests = new Dictionary<string, uint>();
            var other = new Dictionary<string, uint>();
            foreach (var (id, value) in entries)
            {
                if (!_byId.TryGetValue(id, out var name))
                    throw new NotSupportedException("A saved player knowledge entry is absent from this server's catalog.");
                CheckValue(_byName[name], name, value);
                (Quest.Contains(id) ? quests : other).Add(name, value);
            }
            JsonElement? records = book == null ? null : JsonSerializer.SerializeToElement(book.Quests, Json);
            return (JsonSerializer.SerializeToElement(new QuestValues(quests, records), Json),
                JsonSerializer.SerializeToElement(new KnowledgeValues(other), Json));
        }

        private static void CheckValue(KnowledgeObjectInfo entry, string name, uint value) =>
            Require(entry.Type switch
            {
                KnowledgeType.Bool => value <= 1,
                KnowledgeType.Counter => true,
                KnowledgeType.Flags => (value & ~entry.ExpectedFlags) == 0,
                _ => false,
            }, $"Invalid value for '{name}' ({entry.Type}).");

        internal Dictionary<uint, uint> Resolve(Dictionary<string, uint> values, bool? quest)
        {
            var map = new Dictionary<uint, uint>();
            foreach (var (name, value) in values)
            {
                if (!_byName.TryGetValue(name, out var entry))
                    throw new NotSupportedException($"Unknown player knowledge '{name}'.");
                Require(quest == null || Quest.Contains(entry.Id) == quest, $"'{name}' belongs to a different part.");
                CheckValue(entry, name, value);
                map.Add(entry.Id, value);
            }
            return map;
        }
    }

    internal Func<Index> PlayerIndex { get; init; } = () => new(Objects(KnowledgeObjectKind.Player), Mirrors());

    internal static (JsonElement Quests, JsonElement Knowledge) CaptureValues(IReadOnlyDictionary<uint, uint> entries) =>
        new Index(Objects(KnowledgeObjectKind.Player), Mirrors()).Capture(entries, null);

    internal Func<string, QuestDefinition?> FindQuest { get; init; } = id => Quests.Find(id);

    private QuestBook ReadBook(JsonElement records)
    {
        var values = records.Deserialize<Dictionary<string, QuestRecord>>(Json) ??
            throw new InvalidDataException("Expected an object of Kiln quest records.");
        foreach (var (id, value) in values)
        {
            // The engine indexes a book by FullId. Retain unloaded mods' records, but never
            // accept a bare mod quest alias or a shared quest in a personal book.
            var definition = FindQuest(id);
            var delimiter = id.LastIndexOf(':');
            Require(delimiter > 0 ? CharacterSync.ValidModId(id[..delimiter]) && delimiter + 1 < id.Length &&
                id[(delimiter + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') :
                definition != null && definition.FullId == id, $"Expected a full Kiln quest name for '{id}'.");
            Require(definition?.Scope != QuestScope.World, $"World quest '{id}' cannot belong to a character.");
            Require(value != null && Enum.IsDefined(value.Status) &&
                value.StepIndex >= 0 && value.Completions >= 0 && value.Counters != null &&
                value.Counters.Values.All(count => count >= 0) && value.StepOrigin is null or { Length: 3 } &&
                (value.Status != QuestStatus.Active || !string.IsNullOrWhiteSpace(value.StepId)), $"Invalid quest record '{id}'.");
            // The live engine migrates stale saves by falling back to a step index. A profile
            // promises the exact named step and cannot silently substitute a different one.
            if (value is { Status: QuestStatus.Active, StepId: { } step } && definition != null)
                Require(definition.Step(step) != null, $"Unknown step '{step}' in quest '{id}'.");
        }
        return new QuestBook { Quests = values };
    }

    public void ValidateRecords(JsonElement records) => ReadBook(records);

    internal Action<CharacterKey, QuestBook> Store { get; init; } = (key, book) =>
        QuestsInternals.RunAs(QuestsInternals.DataOwner, () => CharacterData.Set(key, BookKey, book));
    internal Func<CharacterKey, QuestBook> Load { get; init; } = key => QuestsInternals.RunAs(QuestsInternals.DataOwner,
        () => CharacterData.TryGet<QuestBook>(key, BookKey, out var book) ? book : new QuestBook());

    public (JsonElement Quests, JsonElement Knowledge) Capture(CharacterKey key, IReadOnlyDictionary<uint, uint> entries) =>
        PlayerIndex().Capture(entries, Load(key));

    public int Points(IReadOnlyDictionary<uint, uint> entries) =>
        Knowledge.Objects(KnowledgeObjectKind.Player).Where(o => o.SkillPoints != 0 && entries.GetValueOrDefault(o.Id) != 0)
            .Sum(o => o.SkillPoints);

    public Action? Apply(CharacterKey key, ServerCharacterWire current, ServerCharacterWire original,
        PartRule? quests, PartRule? knowledge)
    {
        var q = quests?.Mode == PartMode.Set ? Read<QuestValues>(quests) : null;
        var k = knowledge?.Mode == PartMode.Set ? Read<KnowledgeValues>(knowledge) : null;
        var book = q?.Records is { } records ? ReadBook(records) : new QuestBook();
        // Kiln quest books belong to a world. Keep retains that world's book; the client's
        // carried-data sidecar is never a source for someone else's quests.
        Action? write = quests == null || quests.Mode == PartMode.Keep ? null : () => Store(key, book);
        if (k?.Full == true)
        {
            Require(quests?.Mode != PartMode.Keep && q?.Values.Count is null or 0,
                "Full knowledge cannot also keep or set journal values.");
            var index = PlayerIndex();
            var map = index.Resolve(k.Values, null);
            if (quests == null)
            {
                // Reset(knowledge) applies only the non-journal half of a full profile.
                // Both journal knowledge and the corresponding book stay on the server.
                foreach (var id in index.Quest) map.Remove(id);
                foreach (var (id, value) in current.Knowledge)
                    if (index.Quest.Contains(id)) map.Add(id, value);
            }
            current.Knowledge = map;
        }
        else if (quests?.Mode == PartMode.Reset && knowledge?.Mode == PartMode.Reset)
            current.Knowledge = [];
        else if (quests?.Mode == PartMode.Keep && knowledge?.Mode == PartMode.Keep)
            current.Knowledge = new(original.Knowledge);
        else
        {
            var index = PlayerIndex();
            Dictionary<uint, uint> Select(bool journal, PartRule? rule, Dictionary<string, uint>? values)
            {
                if (rule?.Mode == PartMode.Set) return index.Resolve(values!, journal);
                if (rule?.Mode == PartMode.Reset) return [];
                var from = rule?.Mode == PartMode.Keep ? original.Knowledge : current.Knowledge;
                return from.Where(p => index.Quest.Contains(p.Key) == journal).ToDictionary();
            }
            var combined = Select(true, quests, q?.Values);
            foreach (var (id, value) in Select(false, knowledge, k?.Values)) combined.Add(id, value);
            current.Knowledge = combined;
        }
        return write;
    }

    internal static uint[] WorldTargets(IEnumerable<KnowledgeObjectInfo> objects, HashSet<uint> mirrors,
        IReadOnlyDictionary<uint, uint> values) => objects
            .Where(o => o.Kind == KnowledgeObjectKind.World && (o.Is(JournalIds) || mirrors.Contains(o.Id))
                && values.GetValueOrDefault(o.Id) != 0).Select(o => o.Id).Distinct().ToArray();

    internal static int ClearBook(QuestBook book)
    {
        var cleared = book.Quests.Count;
        book.Quests.Clear();
        book.Tracked = null;
        book.Revision++;
        return cleared;
    }

    // World changes are explicit and independent of player-character configuration. Each revoke
    // completes on the game's queue. Never continue a multi-tick reset in a different world.
    private static async Task<WorldQuestResetResult> ResetWorld()
    {
        var cleared = 0;
        try
        {
            var world = Saves.WorldId ?? throw new InvalidOperationException("No saved world is active.");
            if (Knowledge.Categories.State == KnowledgeCategoryState.Reading)
            {
                await Knowledge.WhenCategorized().OnTick();
                if (Saves.WorldId != world)
                    return new(false, 0, "World changed while reading the journal.");
            }
            var objects = Objects(KnowledgeObjectKind.World);
            var ids = WorldTargets(objects, Mirrors(), Knowledge.World.List().ToDictionary(s => s.Id, s => s.Value));
            var book = QuestsInternals.RunAs(QuestsInternals.DataOwner, () => WorldData.Get<QuestBook>(BookKey));
            foreach (var id in ids)
            {
                var result = await Knowledge.World.Revoke(id).OnTick();
                if (Saves.WorldId != world)
                    return new(false, cleared, "World changed during the quest reset.");
                if (!result.Ok || result.After != 0)
                    return new(false, cleared, result.Reason.Length == 0 ? result.Status : result.Reason);
                if (result.Changed) cleared++;
            }
            cleared += ClearBook(book);
            return new(true, cleared);
        }
        catch (Exception error) { return new(false, cleared, error.Message); }
    }
}
